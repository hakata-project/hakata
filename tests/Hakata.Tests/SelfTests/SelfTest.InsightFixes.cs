using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>Word Insights must change only the word they belong to and never lose the user's own edits.</summary>
public partial class SelfTest
{
    sealed class InsightFixProvider : StubTranslationProvider, ITranslationProvider
    {
        public string Source = "Important advice";
        public string Translation = "Важный совет";
        public string? LastSource;
        public string? LastOutput;
        public int InsightsCalls;
        public Exception? InsightsError;
        public string? LastCurrentPhrase;
        public string? LastSpot;
        public ProviderRoute? InsightsRoute;
        public ProviderRoute? ApplyRoute;
        public int ApplyCalls;
        public string? LastChosenVariant;
        public Queue<List<WordInsight>> InsightResults = new();
        public TaskCompletionSource<List<WordInsight>>? InsightsGate;
        public TaskCompletionSource<string>? ApplyGate;

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return Translation;
        }

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            InsightsCalls++;
            if (InsightsError is not null) return Task.FromException<List<WordInsight>>(InsightsError);
            if (InsightsGate is not null) return InsightsGate.Task;
            return Task.FromResult(InsightResults.Count > 0 ? InsightResults.Dequeue() : new List<WordInsight>());
        }

        public Task<List<WordInsight>> InsightsWithOptionsAsync(string text, string translation, string from, string to,
            InsightRequestOptions options, ProviderRoute? routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            InsightsRoute = routeOverride;
            (LastSource, LastOutput) = (text, translation);
            return InsightsAsync(text, translation, from, to, ct, onUsage);
        }

        public override Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase,
            string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            ApplyCalls++;
            (LastSource, LastOutput) = (source, existing);
            LastCurrentPhrase = currentPhrase;
            LastChosenVariant = chosenVariant;
            return ApplyGate?.Task ?? Task.FromResult(existing.Replace(currentPhrase, chosenVariant));
        }

        public Task<string> ApplyInsightWithRouteAsync(string source, string existing, string sourceWord, string currentPhrase,
            string chosenVariant, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            ApplyRoute = routeOverride;
            return ApplyInsightAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, ct, onUsage);
        }

        public Task<string> ApplyInsightAtSpotAsync(string source, string existing, string sourceWord, string currentPhrase,
            string chosenVariant, string targetSpot, string from, string to, ProviderRoute? routeOverride, CancellationToken ct,
            Action<TokenUsage>? onUsage = null)
        {
            LastSpot = targetSpot;
            ApplyRoute = routeOverride;
            return ApplyInsightAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, ct, onUsage);
        }
    }

    static WordInsight NewInsight(string word, string current, params string[] alternatives) => new()
    {
        Word = word,
        Current = current,
        Original = current,
        Alternatives = alternatives.Select(a => new Alternative { Text = a }).ToList(),
    };

    static AppSettings InsightFixSettings() => new()
    {
        PersistenceDisabled = true,
        SaveExtras = true,
        SourceLang = "en",
        TargetLang = "ru",
        Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
    };

    static Task WithInsightMain(InsightFixProvider stub, Func<TranslateViewModel, History, Task> body) => WithTempHomeAsync(async home =>
    {
        var settings = lastInsightSettings = InsightFixSettings();
        var history = lastInsightHistory = new History(home);
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        var speech = new InsightsTestProvider();
        using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator, speech, speech,
            new MicrophoneRecorder(), new FakePlayer());
        vm.InputText = stub.Source;
        await vm.TranslateAsync();
        Assert.Equal(stub.Translation, vm.OutputText);
        await body(vm, history);
    });

    [ThreadStatic] static AppSettings? lastInsightSettings;
    [ThreadStatic] static History? lastInsightHistory;

    static Task WithInsightQuick(InsightFixProvider stub, Func<QuickTranslateViewModel, Task> body) =>
        WithInsightQuick(stub, (vm, _) => body(vm));

    static Task WithInsightQuick(InsightFixProvider stub, Func<QuickTranslateViewModel, History, Task> body) => WithTempHomeAsync(async home =>
    {
        var settings = lastInsightSettings = InsightFixSettings();
        var history = lastInsightHistory = new History(home);
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history);
        vm.SourceText = stub.Source;
        Assert.True(await vm.TranslateAsync());
        await body(vm, history);
    });

    // ---- 1. an AI rewrite must not overwrite text typed meanwhile ---------

    [AvaloniaFact]
    public Task InsightFix_Main_OutputIsReadOnlyWhileAiAppliesVariant()
    {
        var stub = new InsightFixProvider { ApplyGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        return WithInsightMain(stub, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
                vm.Insights = [insight];
                host.UpdateLayout();
                var box = workspace.FindControl<TextBox>("OutputBox")!;
                Assert.False(box.IsReadOnly);

                var apply = vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true);
                Assert.True(box.IsReadOnly);

                stub.ApplyGate!.SetResult("Важная рекомендация");
                Assert.True(await apply);
                Assert.Equal("Важная рекомендация", vm.OutputText);
                Assert.False(box.IsReadOnly);

                stub.ApplyGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var closed = vm.ApplyInsightVariantAsync(insight, "подсказка", useAi: true);
                Assert.True(box.IsReadOnly);
                vm.CloseInsightsCommand.Execute(null);
                Assert.False(box.IsReadOnly);
                stub.ApplyGate.SetResult("поздний ответ");
                Assert.False(await closed);
                Assert.Equal("Важная рекомендация", vm.OutputText);
            }
            finally { host.Close(); }
        });
    }

    // ---- 2. merging a lookup with a full scan -----------------------------

    [Fact]
    public Task InsightFix_Main_MergeWithWiderFragment_IsNotAnEdit()
    {
        var stub = new InsightFixProvider();
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "Важный совет", "Ценная рекомендация")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            await vm.InsightsForPhraseAsync("advice", fromOutput: false, openCard: false);
            await vm.InsightsAsync();
            Assert.Equal(2, stub.InsightsCalls);
            var insight = Assert.Single(vm.Insights);
            Assert.False(insight.CanRevertWord);
            Assert.Equal("Ценная рекомендация", Assert.Single(insight.Alternatives).Text); // "рекомендация" would drop "Важный"
            await vm.RevertInsightWordAsync(insight);
            Assert.Equal("Важный совет", vm.OutputText);
        });
    }

    [Fact]
    public void InsightFix_MergeWithWiderFragment_KeepsEditedWordRevertible()
    {
        var edited = NewInsight("advice", "совет", "рекомендация");
        edited.Current = "рекомендация";
        edited.ActiveVariant = "рекомендация";
        var wider = NewInsight("advice", "Важная рекомендация", "Ценная подсказка");

        var merged = TranslateViewModel.MergeFocusedInsights([edited], [wider]);
        Assert.Equal([wider, edited], merged);
        Assert.False(wider.CanRevertWord);
        Assert.Equal("совет", edited.Original);

        // both survive a later lookup of another word
        var other = NewInsight("important", "Важная", "Ценная");
        Assert.Equal([other, wider, edited], TranslateViewModel.MergeFocusedInsights(merged, [other]));
    }

    // ---- 3. manual edits --------------------------------------------------

    [Fact]
    public Task InsightFix_Main_RetypingALetter_KeepsInsightOnItsWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "Важный совет, не рекомендация" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            vm.OutputText = "Важный сове, не рекомендация";
            vm.OutputText = "Важный совет, не рекомендация";
            Assert.Equal("совет", insight.Current);
            await vm.RevertInsightWordAsync(insight);
            Assert.Equal("Важный совет, не рекомендация", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_Quick_RetypingALetter_KeepsInsightOnItsWord() =>
        WithInsightQuick(new InsightFixProvider { Translation = "Важный совет, не рекомендация" }, async vm =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            vm.OutputText = "Важный сове, не рекомендация";
            vm.OutputText = "Важный совет, не рекомендация";
            Assert.Equal("совет", insight.Current);
            await vm.RevertInsightWordAsync(insight);
            Assert.Equal("Важный совет, не рекомендация", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_IdenticalWords_AreNotGuessed() =>
        WithInsightMain(new InsightFixProvider { Translation = "совет друга, совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            TypeInto(vm, "сове друга, совет врача", "совет друга, совет врача");
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.Equal("совет друга, совет врача", vm.OutputText);

            // the user points at the word instead
            var second = vm.OutputText.LastIndexOf("совет", StringComparison.Ordinal);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация",
                selectionStart: second, selectionEnd: second + "совет".Length));
            Assert.Equal("совет друга, рекомендация врача", vm.OutputText);
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("совет друга, совет врача", vm.OutputText);
        });

    /// <summary>Reverts the word at <paramref name="start"/>, which the user has to click: it has identical ones.</summary>
    static async Task RevertByClick(TranslateViewModel vm, WordInsight insight, int start)
    {
        var text = vm.OutputText;
        Assert.False(await vm.RevertInsightWordAsync(insight));
        Assert.Equal(text, vm.OutputText);
        Assert.Contains(start, vm.InsightPick!.Places);
        Assert.True(await vm.PickInsightPlaceAsync(start));
        Assert.Null(vm.InsightPick);
        Assert.False(insight.CanRevertWord);
    }

    static void TypeInto(TranslateViewModel vm, params string[] steps)
    {
        foreach (var step in steps) vm.OutputText = step;
    }

    /// <summary>Types <paramref name="text"/> letter by letter at <paramref name="position"/>.</summary>
    static void TypeAt(TranslateViewModel vm, int position, string text)
    {
        foreach (var letter in text)
            vm.OutputText = vm.OutputText.Insert(position++, letter.ToString());
    }

    [Theory]
    [InlineData("Важный совет врача", "совет", "хороший совет", "Важный совет врача")] // the added word is deleted
    [InlineData("这是建议", "建议", "好建议", "这是建议")]
    public Task InsightFix_DeletingTheWordAVariantAdded_RestoresTheOriginal(string text, string current, string variant, string afterDelete) =>
        WithInsightMain(new InsightFixProvider { Translation = text }, async (vm, _) =>
        {
            var insight = NewInsight("advice", current, variant);
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, variant));
            vm.OutputText = afterDelete;
            Assert.Equal(current, insight.Current);
            Assert.False(insight.CanRevertWord);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, variant));
        });

    [Fact]
    public Task InsightFix_VariantTypedElsewhere_IsNotTheInsightsWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "совет друга, совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
            vm.Insights = [insight];
            TypeAt(vm, 5, "ы");
            TypeAt(vm, vm.OutputText.Length, ". Это рекомендация");
            Assert.False(insight.CanRevertWord);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "подсказка"));
            Assert.Equal("советы друга, подсказка врача. Это рекомендация", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_InflectedByHand_VariantLeavesOtherWordsAlone() =>
        WithInsightMain(new InsightFixProvider { Translation = "Важный совет, а не рекомендация" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
            vm.Insights = [insight];
            TypeAt(vm, "Важный совет".Length, "ы");
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "подсказка"));
            Assert.Equal("Важный советы, а не рекомендация", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_MissingWord_IsMarkedUntilItReturns() =>
        WithInsightMain(new InsightFixProvider { Translation = "Важный совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.False(insight.IsMissing);
            vm.OutputText = "Важный  врача";
            Assert.True(insight.IsMissing);
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.Null(vm.InsightPick);
            Assert.Equal(Loc.T("VM_Translate_InsightWordMissing"), vm.Status);
            TypeAt(vm, "Важный ".Length, "совет");
            Assert.False(insight.IsMissing);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.Equal("Важный рекомендация врача", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_RetypingADroppedWord_RestoresTheOriginal() =>
        WithInsightMain(new InsightFixProvider { Translation = "Это очень важный совет" }, async (vm, _) =>
        {
            var insight = NewInsight("very important", "очень важный", "важный");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "важный"));
            Assert.Equal("Это важный совет", vm.OutputText);
            TypeAt(vm, "Это ".Length, "очень ");
            Assert.False(insight.CanRevertWord);
            Assert.False(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("Это очень важный совет", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_ReplacingTheWholeText_DoesNotBindToWordsTypedLater() =>
        WithInsightMain(new InsightFixProvider(), (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            vm.OutputText = "Другой текст. ";
            TypeAt(vm, vm.OutputText.Length, "Это рекомендация");
            Assert.False(insight.CanRevertWord);
            return Task.CompletedTask;
        });

    [Fact]
    public Task InsightFix_OriginalPutBackByHand_EndsTheEdit() =>
        WithInsightMain(new InsightFixProvider { Translation = "Важный совет врача, совет друга" }, async (vm, _) =>
        {
            var insight = NewInsight("doctor's advice", "совет врача", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            vm.OutputText = "Важный , совет друга";
            Assert.True(insight.CanRevertWord);
            TypeAt(vm, "Важный ".Length, "совет врача");
            Assert.False(insight.CanRevertWord);
            Assert.False(insight.IsMissing);
        });

    // ---- 4. the selected word opens its own insight -----------------------

    [Fact]
    public Task InsightFix_Main_SelectedWord_NeverOpensAnotherWordsInsight() =>
        WithInsightMain(new InsightFixProvider { Translation = "Важный совет и ценный опыт" }, async (vm, _) =>
        {
            var important = NewInsight("important", "Важный", "ценный", "значимый");
            vm.Insights = [important, NewInsight("valuable", "ценный", "полезный")];
            Assert.Equal("valuable", vm.FindCachedInsightForPhrase("ценный", fromOutput: true)?.Word);

            vm.Insights = [important];
            Assert.Null(await vm.InsightsForPhraseAsync("ценный", fromOutput: true, openCard: false)); // asks the provider instead
        });

    [Fact]
    public Task InsightFix_Quick_SelectedWord_NeverOpensAnotherWordsInsight() =>
        WithInsightQuick(new InsightFixProvider { Translation = "Важный совет и ценный опыт" }, async vm =>
        {
            vm.Insights = [NewInsight("important", "Важный", "ценный"), NewInsight("valuable", "ценный", "полезный")];
            await vm.InsightsForPhraseAsync("ценный", fromOutput: true);
            Assert.Equal("valuable", vm.PopoverInsight?.Word);
        });

    [AvaloniaFact]
    public Task InsightFix_LocalApply_IgnoresSelectionOfAnotherWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "Важный совет и ценный опыт" }, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                var insight = NewInsight("important", "Важный", "ценный", "значимый");
                vm.Insights = [insight];
                vm.PopoverInsight = insight;
                host.UpdateLayout();
                var box = workspace.FindControl<TextBox>("OutputBox")!;
                box.SelectionStart = box.Text!.IndexOf("ценный", StringComparison.Ordinal);
                box.SelectionEnd = box.SelectionStart + "ценный".Length;
                await workspace.ApplyVariantFromControlAsync(ChipOf(insight, insight.Alternatives[1]));
                Assert.Equal("Значимый совет и ценный опыт", vm.OutputText);
            }
            finally { host.Close(); }
        });

    [Fact]
    public Task InsightFix_Quick_LocalApply_IgnoresSelectionOfAnotherWord() =>
        WithInsightQuick(new InsightFixProvider { Translation = "Важный совет и ценный опыт" }, async vm =>
        {
            var insight = NewInsight("important", "Важный", "ценный", "значимый");
            vm.Insights = [insight];
            var start = vm.OutputText.IndexOf("ценный", StringComparison.Ordinal);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "значимый", selectionStart: start, selectionEnd: start + "ценный".Length));
            Assert.Equal("Значимый совет и ценный опыт", vm.OutputText);
        });

    // ---- 5. repeated words ------------------------------------------------

    [Fact]
    public Task InsightFix_Main_Revert_ChangesTheReplacedOccurrence_AlsoAfterRestart() =>
        WithInsightMain(new InsightFixProvider { Translation = "рекомендация друга и совет врача" }, async (vm, history) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.Equal("рекомендация друга и рекомендация врача", vm.OutputText);
            Assert.True(InsightMatcher.TryFindSpan(vm.OutputText, insight, out var underlined, out _));
            Assert.Equal(vm.OutputText.LastIndexOf("рекомендация", StringComparison.Ordinal), underlined);

            var entry = history.Entries.First();
            vm.LoadFromQuickTranslate(entry.Source, entry.From, entry.To, entry); // the insights come back from their JSON
            Assert.NotSame(insight, vm.Insights[0]);
            await RevertByClick(vm, vm.Insights[0], "рекомендация друга и ".Length);
            Assert.Equal("рекомендация друга и совет врача", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_Quick_Revert_ChangesTheReplacedOccurrence() =>
        WithInsightQuick(new InsightFixProvider { Translation = "рекомендация друга и совет врача" }, async vm =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("рекомендация друга и совет врача", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_Main_RevertAfterAiApply_RestoresTheAdjectiveToo()
    {
        var stub = new InsightFixProvider { Translation = "рекомендация друга и важный совет врача", ApplyGate = new() };
        stub.ApplyGate.SetResult("рекомендация друга и важная рекомендация врача");
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("рекомендация друга и важный совет врача", vm.OutputText);
        });
    }

    [Fact]
    public Task InsightFix_Main_AfterOtherChanges_RevertAsksWhichWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "мнение друга и совет врача" }, async (vm, _) =>
        {
            var opinion = NewInsight("opinion", "мнение", "рекомендация");
            var advice = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [opinion, advice];
            Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация"));
            Assert.True(await vm.ApplyInsightVariantAsync(opinion, "рекомендация"));
            vm.OutputText = "Одна рекомендация: " + vm.OutputText; // typed by hand
            Assert.Equal("Одна рекомендация: рекомендация друга и рекомендация врача", vm.OutputText);

            await RevertByClick(vm, advice, vm.OutputText.LastIndexOf("рекомендация", StringComparison.Ordinal));
            Assert.Equal("Одна рекомендация: рекомендация друга и совет врача", vm.OutputText);
            await RevertByClick(vm, opinion, "Одна рекомендация: ".Length);
            Assert.Equal("Одна рекомендация: мнение друга и совет врача", vm.OutputText);
        });

    [Theory]
    [InlineData("совет друга и совет отца", "совет и совет отца", false)]
    [InlineData("совет отца и совет друга помогли", "совет отца и совет помогли", false)]
    [InlineData("совет друга и совет отца", "совет и совет отца", true)]
    [InlineData("совет отца и совет друга помогли", "совет отца и совет помогли", true)]
    public Task InsightFix_Revert_AfterVariantThatIsTheStartOfThePhrase(string text, string applied, bool useAi) =>
        WithInsightMain(new InsightFixProvider { Translation = text }, async (vm, _) =>
        {
            var insight = NewInsight("friend's advice", "совет друга", "совет");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "совет", useAi));
            Assert.Equal(applied, vm.OutputText);
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal(text, vm.OutputText);
        });

    [AvaloniaFact]
    public Task InsightFix_SelectingOneOfTwoSameWords_OpensThatWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "мнение друга и совет врача, рекомендация отца" }, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                var opinion = NewInsight("opinion", "мнение", "рекомендация");
                var advice = NewInsight("advice", "совет", "рекомендация");
                vm.Insights = [opinion, advice];
                Assert.True(await vm.ApplyInsightVariantAsync(opinion, "рекомендация"));
                Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация"));
                Assert.Equal("рекомендация друга и рекомендация врача, рекомендация отца", vm.OutputText);
                host.UpdateLayout();
                var box = workspace.FindControl<TextBox>("OutputBox")!;

                async Task<WordInsight?> Open(int start)
                {
                    workspace.TryCloseWordInsightPopover();
                    vm.PopoverInsight = null;
                    box.Focus();
                    box.SelectionStart = start;
                    box.SelectionEnd = start + "рекомендация".Length;
                    host.UpdateLayout();
                    await workspace.TriggerInsightsShortcutAsync();
                    return vm.PopoverInsight;
                }

                Assert.Same(advice, await Open("рекомендация друга и ".Length));
                Assert.Null(await Open(vm.OutputText.LastIndexOf("рекомендация", StringComparison.Ordinal))); // nobody replaced this one
                Assert.Null(await Open(0)); // the text has changed since this one was replaced
            }
            finally { host.Close(); }
        });

    [Fact]
    public Task InsightFix_Quick_SelectingAnotherSameWord_DoesNotOpenTheEditedOne()
    {
        var stub = new InsightFixProvider { Translation = "рекомендация друга и совет врача" };
        return WithInsightQuick(stub, async vm =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            await vm.InsightsForPhraseAsync("рекомендация", fromOutput: true, outputStart: "рекомендация друга и ".Length);
            Assert.Equal(0, stub.InsightsCalls);
            await vm.InsightsForPhraseAsync("рекомендация", fromOutput: true, outputStart: 0);
            Assert.Equal(1, stub.InsightsCalls); // a new lookup, not the other word
        });
    }

    [Theory]
    [InlineData("Рекомендация друга лучше совета врача", "совета", "Рекомендация друга лучше рекомендации врача", 25)]
    [InlineData("Без совета врача рекомендация друга бесполезна", "совета", "Без рекомендации врача рекомендация друга бесполезна", 4)]
    [InlineData("Этот, как рекомендация отца, совет врача важен", "совет", "Эта, как рекомендация отца, рекомендация врача важна", null)]
    [InlineData("совет врача и рекомендация отца важны\n", "совет", "рекомендация врача и рекомендация отца важны", 0)]
    public Task InsightFix_AiRewrite_KnowsThePlaceOnlyWhenItIsCertain(string text, string current, string answer, int? place)
    {
        var stub = new InsightFixProvider { Translation = text, ApplyGate = new() };
        stub.ApplyGate.SetResult(answer);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", current, "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            Assert.Equal(place, insight.OutputStart);
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal(text, vm.OutputText);
        });
    }

    [Fact]
    public Task InsightFix_AiRewriteOfSeveralSpots_KeepsOtherInsightsOnTheirWords()
    {
        var stub = new InsightFixProvider { Translation = "мой взгляд важен: рекомендация отца и совет врача хороши", ApplyGate = new() };
        stub.ApplyGate.SetResult("моя позиция важна: рекомендация отца и рекомендация врача хорошие");
        return WithInsightMain(stub, async (vm, _) =>
        {
            var view = NewInsight("view", "взгляд", "позиция");
            var advice = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [view, advice];
            Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация"));
            Assert.True(await vm.ApplyInsightVariantAsync(view, "позиция", useAi: true));
            await RevertByClick(vm, advice, vm.OutputText.LastIndexOf("рекомендация", StringComparison.Ordinal));
            Assert.Equal("моя позиция важна: рекомендация отца и совет врача хорошие", vm.OutputText);
        });
    }

    [Theory]
    [InlineData("Это рекомендация друга, а не врача")] // deleted with its space
    [InlineData("Это рекомендация друга, а идея врача")] // typed over "не совет"
    public Task InsightFix_WordDeletedWithItsNeighbour_LeavesOtherWordsAlone(string afterDelete) =>
        WithInsightMain(new InsightFixProvider { Translation = "Это рекомендация друга, а не совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
            vm.Insights = [insight];
            vm.OutputText = afterDelete;
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "подсказка"));
            Assert.Equal(afterDelete, vm.OutputText);
        });

    [Theory]
    [InlineData("рекомендация друга и врача")] // the word and its space
    [InlineData("")] // the whole text
    public Task InsightFix_DeleteAndUndo_RevertsTheSameWord(string afterDelete) =>
        WithInsightMain(new InsightFixProvider { Translation = "рекомендация друга и совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            TypeInto(vm, afterDelete, vm.OutputText); // exactly the text after the replacement: the place is certain
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("рекомендация друга и совет врача", vm.OutputText);
        });

    [Theory]
    [InlineData("advice")] // the model names the same source word for both
    [InlineData("tip")]
    public Task InsightFix_LookupOfOneOfTwoSameWords_BelongsToTheSelectedOne(string lookedUpWord)
    {
        var stub = new InsightFixProvider { Translation = "мнение друга и совет врача" };
        stub.InsightResults.Enqueue([NewInsight(lookedUpWord, "совет", "подсказка")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var edited = NewInsight("advice", "мнение", "совет");
            vm.Insights = [edited];
            Assert.True(await vm.ApplyInsightVariantAsync(edited, "совет"));

            var second = "совет друга и ".Length;
            var lookedUp = await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false, outputStart: second);
            Assert.False(lookedUp!.CanRevertWord);
            Assert.Same(edited, await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false, outputStart: 0));

            Assert.True(await vm.ApplyInsightVariantAsync(lookedUp, "подсказка"));
            Assert.Equal("совет друга и подсказка врача", vm.OutputText);
            Assert.True(await vm.RevertInsightWordAsync(edited) || await vm.PickInsightPlaceAsync(0));
            Assert.Equal("мнение друга и подсказка врача", vm.OutputText);
        });
    }

    [Fact]
    public Task InsightFix_Quick_LookupOfOneOfTwoSameWords_BelongsToTheSelectedOne()
    {
        var stub = new InsightFixProvider { Translation = "совет друга и совет врача" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "подсказка")]);
        return WithInsightQuick(stub, async vm =>
        {
            await vm.InsightsForPhraseAsync("совет", fromOutput: true, outputStart: "совет друга и ".Length);
            Assert.True(await vm.ApplyInsightVariantAsync(vm.Insights[0], "подсказка"));
            Assert.Equal("совет друга и подсказка врача", vm.OutputText);
        });
    }

    [Fact]
    public Task InsightFix_EditedInsight_IgnoresTheSameWordSelectedElsewhere() =>
        WithInsightQuick(new InsightFixProvider { Translation = "рекомендация друга и совет врача" }, async vm =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "подсказка",
                selectionStart: 0, selectionEnd: "рекомендация".Length));
            Assert.Equal("рекомендация друга и подсказка врача", vm.OutputText);
        });

    [Theory]
    [InlineData("Есть мнение. Рекомендация врача важна", "Рекомендация врача важна")]
    [InlineData("мнение друга, рекомендация врача", "рекомендация врача")]
    public Task InsightFix_EditedWordDeleted_RevertNeverTakesTheIdenticalOne(string text, string afterDelete) =>
        WithInsightMain(new InsightFixProvider { Translation = text }, async (vm, _) =>
        {
            var insight = NewInsight("opinion", "мнение", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            vm.OutputText = afterDelete;
            vm.Insights = [insight]; // a reload of the list must not make it certain either
            Assert.False(await vm.RevertInsightWordAsync(insight));
            Assert.Equal(afterDelete, vm.OutputText);
            Assert.Single(vm.InsightPick!.Places);
        });

    [Fact]
    public Task InsightFix_AiApplyAndRevert_LeaveTheNeighbourUsable()
    {
        var stub = new InsightFixProvider { ApplyGate = new() };
        stub.ApplyGate.SetResult("Важная рекомендация");
        return WithInsightMain(stub, async (vm, _) =>
        {
            var important = NewInsight("important", "Важный", "ценный");
            var advice = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [important, advice];
            Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация", useAi: true));
            Assert.True(important.IsMissing);
            stub.ApplyGate = new();
            stub.ApplyGate.SetResult("Важный совет");
            Assert.True(await vm.RevertInsightWordAsync(advice));
            Assert.False(important.IsMissing);
            Assert.True(await vm.ApplyInsightVariantAsync(important, "ценный"));
            Assert.Equal("Ценный совет", vm.OutputText);
        });
    }

    // ---- the AI changes the chosen one of identical words -------------------

    [Theory]
    [InlineData("совет друга, рекомендация врача", true)] // the chosen one
    [InlineData("совет друга, хорошая рекомендация врача", true)]
    [InlineData("совет друга, хороший совет врача", true)] // the variant only adds a word
    [InlineData("рекомендация друга, совет врача", false)] // the other one
    [InlineData("рекомендация друга, совет доктора", false)] // the other one and a word near the chosen one
    [InlineData("рекомендация друга, рекомендация врача", false)] // both
    [InlineData("совет друга, ⟦рекомендация⟧ врача", false)] // the marks leaked
    public Task InsightFix_AiAnswer_IsUsedOnlyWhenItChangesTheChosenWord(string answer, bool isUsed)
    {
        var stub = new InsightFixProvider { Translation = "совет друга, совет врача", ApplyGate = new() };
        stub.ApplyGate.SetResult(answer);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "хороший совет");
            vm.Insights = [insight];
            var variant = answer.Contains("хороший", StringComparison.Ordinal) ? "хороший совет" : "рекомендация";
            Assert.False(await vm.ApplyInsightVariantAsync(insight, variant, useAi: true));
            Assert.Equal(0, stub.ApplyCalls); // nothing is paid for before the user has chosen
            Assert.Equal(isUsed, await vm.PickInsightPlaceAsync("совет друга, ".Length));
            Assert.Equal(1, stub.ApplyCalls);
            Assert.Equal("совет друга, ⟦совет⟧ врача", stub.LastSpot);
            Assert.Equal(isUsed ? answer : stub.Translation, vm.OutputText);
            Assert.Equal(isUsed, insight.CanRevertWord);
            if (!isUsed)
            {
                Assert.Equal(Loc.T("VM_Translate_AiChangedOtherWord"), vm.Status);
                Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
                Assert.NotNull(vm.InsightPick); // the next attempt asks again
            }
        });
    }

    [Fact]
    public void InsightFix_AiTarget_MarksAFragmentThatOccursOnce()
    {
        var line = "Дай совет врачу и ещё раз дай совет врачу, а потом напиши письмо домой.\n";
        var text = line + line + "Конец. " + line;
        var insight = NewInsight("advice", "совет");
        var start = text.LastIndexOf("совет", StringComparison.Ordinal);
        var spot = InsightAiTarget.For(text, insight, start).Spot;
        var fragment = spot.Replace("⟦", "").Replace("⟧", "");
        Assert.Equal(text.IndexOf(fragment, StringComparison.Ordinal), text.LastIndexOf(fragment, StringComparison.Ordinal));
        Assert.Equal(start, text.IndexOf(fragment, StringComparison.Ordinal) + spot.IndexOf('⟦'));

        Assert.Equal("", InsightAiTarget.For("Дай совет врачу", insight, 4).Spot); // nothing to tell apart
    }

    [Theory]
    [InlineData("⟦совет⟧")]
    [InlineData("")]
    public async Task InsightFix_AiRequest_NamesTheChosenWordOnlyWhenNeeded(string spot)
    {
        var body = "";
        using var http = new HttpClient(new CapturingHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return "{\"choices\":[{\"message\":{\"content\":\"{\\\"translation\\\":\\\"ok\\\"}\"}}]}";
        }));
        var settings = InsightFixSettings();
        ITranslationProvider provider = new OpenAiCompatibleProvider(http, settings);
        Assert.Equal("ok", await provider.ApplyInsightAtSpotAsync("a", "b", "advice", "совет", "рекомендация", spot, "en", "ru",
            routeOverride: null, TestContext.Current.CancellationToken));
        var marked = System.Text.RegularExpressions.Regex.Unescape(body);
        Assert.Equal(spot.Length > 0, marked.Contains("TARGET SPOT:\n⟦совет⟧", StringComparison.Ordinal));
        Assert.Equal(spot.Length > 0, marked.Contains("replace ONLY the occurrence marked", StringComparison.Ordinal));
        Assert.Equal(Prompts.ApplyInsightSystem("en", "ru"), Prompts.ApplyInsightSystem("en", "ru", hasTargetSpot: false));
    }

    sealed class CapturingHandler(Func<HttpRequestMessage, Task<string>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            new(System.Net.HttpStatusCode.OK) { Content = new StringContent(await respond(request), System.Text.Encoding.UTF8, "application/json") };
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Click_AiReplacesTheClickedWord_AndUndoBringsItBack(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендация");
        return WithInsightWindow(isQuick, "совет друга, совет врача", insight, (host, box, pick, text) =>
        {
            var stub = lastInsightStub!;
            ApplyWithAi(box, insight);
            Assert.Equal(0, stub.ApplyCalls);
            Assert.Equal(2, pick()!.Places.Count);
            PressEscape(host);
            Assert.Null(pick());
            Assert.Equal(0, stub.ApplyCalls);

            stub.ApplyGate = new(); // the request is running while the box is read-only
            ApplyWithAi(box, insight);
            ClickWord(host, box, "совет друга, ".Length);
            Assert.True(box.IsReadOnly);
            Assert.Equal(1, stub.ApplyCalls);
            stub.ApplyGate.SetResult("совет друга, рекомендация врача");
            Settle(host);
            Assert.Equal("совет друга, рекомендация врача", text());
            Assert.False(box.IsReadOnly);
            Assert.True(insight.CanRevertWord);

            PressUndo(host, box);
            Assert.Equal("совет друга, совет врача", text());
            Assert.False(insight.CanRevertWord);
        });
    }

    [Fact]
    public Task InsightFix_LookupReturnsAWordStandingElsewhere_TheSelectedOneIsReplaced()
    {
        var stub = new InsightFixProvider { Translation = "Ваш совет хорош, но без совета врача нельзя" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендации")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var start = vm.OutputText.IndexOf("совета", StringComparison.Ordinal);
            var insight = await vm.InsightsForPhraseAsync("совета", fromOutput: true, openCard: false, outputStart: start);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендации"));
            Assert.Equal("Ваш совет хорош, но без рекомендации врача нельзя", vm.OutputText);
        });
    }

    [Theory]
    [InlineData("Он дал мне рекомендацию. Рекомендация врача — другое дело, а она была полезна.", "рекомендацию")] // inflected
    [InlineData("Он мне посоветовал. Рекомендация врача — другое дело, а это было полезно.", "рекомендация")] // not found
    [InlineData("Он дал мне пару слов. Рекомендация врача — другое дело, а они были полезны.", "рекомендация")]
    public Task InsightFix_RevertAfterAiAndAnEdit_AsksWhenTheSameWordStandsElsewhere(string answer, string offered)
    {
        var stub = new InsightFixProvider { Translation = "Он дал мне совет. Рекомендация врача — другое дело, а он был полезен.", ApplyGate = new() };
        stub.ApplyGate.SetResult(answer);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            vm.OutputText = answer + " Да.";
            Assert.False(await vm.RevertInsightWordAsync(insight));
            Assert.Equal(answer + " Да.", vm.OutputText);
            Assert.Equal(answer.IndexOf(offered, StringComparison.OrdinalIgnoreCase), Assert.Single(vm.InsightPick!.Places));
        });
    }

    // ---- reverting an AI replacement ----------------------------------------

    delegate Task<bool> ApplyInsightAction(WordInsight insight, string text, int selectionStart, int selectionEnd, bool useAi = true);

    /// <summary>The same steps in the main window and in Quick Translate.</summary>
    sealed record InsightActions(
        ApplyInsightAction Apply, Func<WordInsight, Task<bool>> Revert,
        Func<string> Text, Action<string> Edit, Func<InsightPick?> Pick, Action<WordInsight[]> Show,
        Func<Task> Scan, Func<Task> Refresh, Func<string, int, Task> LookUp, Func<List<WordInsight>> Insights,
        Func<string, Task> LookUpSource, Func<WordInsight, Task> More, Func<string> Status);

    static Task WithInsightActions(bool isQuick, InsightFixProvider stub, Func<InsightActions, Task> body) => isQuick
        ? WithInsightQuick(stub, vm => body(new InsightActions(
            (insight, text, from, to, useAi) => vm.ApplyInsightVariantAsync(insight, text, useAi, selectionStart: from, selectionEnd: to),
            insight => vm.RevertInsightWordAsync(insight),
            () => vm.OutputText, text => vm.OutputText = text, () => vm.InsightPick, insights => vm.Insights = [.. insights],
            vm.InsightsAsync, vm.RefreshInsightsAsync,
            (phrase, start) => vm.InsightsForPhraseAsync(phrase, fromOutput: true, outputStart: start), () => vm.Insights,
            phrase => vm.InsightsForPhraseAsync(phrase, fromOutput: false), insight => vm.MoreInsightVariantsAsync(insight),
            () => vm.Status)))
        : WithInsightMain(stub, (vm, _) => body(new InsightActions(
            (insight, text, from, to, useAi) => vm.ApplyInsightVariantAsync(insight, text, useAi, selectionStart: from, selectionEnd: to),
            insight => vm.RevertInsightWordAsync(insight),
            () => vm.OutputText, text => vm.OutputText = text, () => vm.InsightPick, insights => vm.Insights = [.. insights],
            vm.InsightsAsync, vm.RefreshInsightsAsync,
            (phrase, start) => vm.InsightsForPhraseAsync(phrase, fromOutput: true, outputStart: start), () => vm.Insights,
            phrase => vm.InsightsForPhraseAsync(phrase, fromOutput: false), insight => vm.MoreInsightVariantsAsync(insight),
            () => vm.Status)));

    static void AnswerWith(InsightFixProvider stub, string answer)
    {
        stub.ApplyGate = new();
        stub.ApplyGate.SetResult(answer);
    }

    [Theory]
    [InlineData(false, "My old friend's house is big.", "old friend", "longtime companion", "My longtime companion's house is big.")]
    [InlineData(true, "My old friend's house is big.", "old friend", "longtime companion", "My longtime companion's house is big.")]
    [InlineData(false, "He often works late.", "often", "usually", "Usually he works late.")]
    [InlineData(true, "He often works late.", "often", "usually", "Usually he works late.")]
    [InlineData(false, "Дай важный совет, если можешь.", "важный совет", "ценная рекомендация", "Дай ценную рекомендацию если можешь.")]
    [InlineData(true, "Дай важный совет, если можешь.", "важный совет", "ценная рекомендация", "Дай ценную рекомендацию если можешь.")]
    [InlineData(false, "Он мне дал совет.", "совет", "рекомендация", "Он мне посоветовал.")] // the variant is not in the answer
    [InlineData(true, "Он мне дал совет.", "совет", "рекомендация", "Он мне посоветовал.")]
    public Task InsightFix_RevertRightAfterAi_RestoresTheExactText(bool isQuick, string text, string word, string variant, string answer)
    {
        var stub = new InsightFixProvider { Translation = text };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var insight = NewInsight("w", word, variant);
            ui.Show([insight]);
            AnswerWith(stub, answer);
            Assert.True(await ui.Apply(insight, variant, 0, 0));
            stub.ApplyGate = null;
            Assert.True(await ui.Revert(insight));
            Assert.Equal(text, ui.Text());
            Assert.False(insight.CanRevertWord);
            Assert.False(insight.IsMissing);
            Assert.Equal(1, stub.ApplyCalls); // the previous text is known, so there is nothing to ask the model for
        });
    }

    [Theory]
    [InlineData(false, "My old friend's house is big.", "old friend", "longtime companion", "My longtime companion's house is big.", "My old friend's house is big. Yes.")]
    [InlineData(true, "My old friend's house is big.", "old friend", "longtime companion", "My longtime companion's house is big.", "My old friend's house is big. Yes.")]
    [InlineData(false, "He often works late.", "often", "usually", "Usually he works late.", "Often he works late. Yes.")]
    [InlineData(true, "He often works late.", "often", "usually", "Usually he works late.", "Often he works late. Yes.")]
    [InlineData(false, "Дай важный совет, если можешь.", "важный совет", "ценная рекомендация", "Дай ценную рекомендацию если можешь.", "Дай важный совет если можешь. Yes.")]
    [InlineData(true, "Дай важный совет, если можешь.", "важный совет", "ценная рекомендация", "Дай ценную рекомендацию если можешь.", "Дай важный совет если можешь. Yes.")]
    public Task InsightFix_RevertAfterAiAndAnEdit_ChangesOnlyTheReplacedWord(
        bool isQuick, string text, string word, string variant, string answer, string reverted)
    {
        var stub = new InsightFixProvider { Translation = text };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var insight = NewInsight("w", word, variant);
            ui.Show([insight]);
            AnswerWith(stub, answer);
            Assert.True(await ui.Apply(insight, variant, 0, 0));
            ui.Edit(answer + " Yes.");
            Assert.True(await ui.Revert(insight));
            Assert.Equal(reverted, ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_RevertAfterSeveralVariants_RestoresTheFirstText(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Это важное мнение врача" };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var insight = NewInsight("opinion", "мнение", "рекомендация", "совет");
            ui.Show([insight]);
            AnswerWith(stub, "Это важная рекомендация врача");
            Assert.True(await ui.Apply(insight, "рекомендация", 0, 0));
            AnswerWith(stub, "Это важный совет врача");
            Assert.True(await ui.Apply(insight, "совет", 0, 0));
            Assert.True(await ui.Revert(insight));
            Assert.Equal("Это важное мнение врача", ui.Text());
            Assert.Equal(2, stub.ApplyCalls);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_RevertOfOneWord_KeepsTheWordReplacedAfterIt(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Важное мнение врача и друга" };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var opinion = NewInsight("opinion", "мнение", "совет");
            var friend = NewInsight("friend", "друга", "соседа");
            ui.Show([opinion, friend]);
            AnswerWith(stub, "Важный совет врача и друга");
            Assert.True(await ui.Apply(opinion, "совет", 0, 0));
            AnswerWith(stub, "Важный совет врача и соседа");
            Assert.True(await ui.Apply(friend, "соседа", 0, 0));
            Assert.True(await ui.Revert(opinion));
            Assert.Equal("Важный мнение врача и соседа", ui.Text());
            Assert.True(friend.CanRevertWord);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_RevertOfTheLastWord_LeavesTheEarlierOneRevertible(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Важное мнение врача и друга" };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var opinion = NewInsight("opinion", "мнение", "совет");
            var friend = NewInsight("friend", "друга", "соседа");
            ui.Show([opinion, friend]);
            AnswerWith(stub, "Важный совет врача и друга");
            Assert.True(await ui.Apply(opinion, "совет", 0, 0));
            AnswerWith(stub, "Важный совет врача и соседа");
            Assert.True(await ui.Apply(friend, "соседа", 0, 0));
            Assert.True(await ui.Revert(friend));
            Assert.Equal("Важный совет врача и друга", ui.Text());
            Assert.True(await ui.Revert(opinion));
            Assert.Equal("Важное мнение врача и друга", ui.Text());
            Assert.Equal(2, stub.ApplyCalls);
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public Task InsightFix_AfterRevert_TheNextVariantGoesToTheSameWord(bool isQuick, bool useAi)
    {
        var stub = new InsightFixProvider { Translation = "совет друга, совет врача" };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
            ui.Show([insight]);
            AnswerWith(stub, "совет друга, рекомендация врача");
            Assert.True(await ui.Apply(insight, "рекомендация", 13, 18, useAi));
            Assert.True(await ui.Revert(insight));
            AnswerWith(stub, "совет друга, подсказка врача");
            Assert.True(await ui.Apply(insight, "подсказка", 0, 0, useAi)); // the selection is gone, the place is known
            Assert.Equal("совет друга, подсказка врача", ui.Text());
        });
    }

    [Fact]
    public Task InsightFix_RevertAfterManyVariants_RestoresTheFirstText()
    {
        var stub = new InsightFixProvider { Translation = "Важный совет врача" };
        return WithInsightActions(isQuick: false, stub, async ui =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            ui.Show([insight]);
            for (var i = 0; i < 30; i++) // more than the insight remembers
                Assert.True(await ui.Apply(insight, "вариант" + i, 0, 0, false));
            Assert.True(await ui.Revert(insight));
            Assert.Equal("Важный совет врача", ui.Text());
            Assert.Equal("совет", insight.Current);
            Assert.False(insight.CanRevertWord);
        });
    }

    [Fact]
    public Task InsightFix_RevertAfterMovingToAnotherWindow_RestoresTheExactText()
    {
        var stub = new InsightFixProvider { Translation = "He often works late." };
        return WithInsightActions(isQuick: false, stub, async ui =>
        {
            var insight = NewInsight("w", "often", "usually");
            ui.Show([insight]);
            AnswerWith(stub, "Usually he works late.");
            Assert.True(await ui.Apply(insight, "usually", 0, 0));
            var copy = insight.Clone();
            ui.Show([copy]);
            Assert.True(await ui.Revert(copy));
            Assert.Equal("He often works late.", ui.Text());
            Assert.False(copy.CanRevertWord);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_AiChangesTheOtherIdenticalWordAndANeighbour_IsRejected(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "朋友的建议很好，医生的建议很重要。" };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var insight = NewInsight("advice", "建议", "意见");
            ui.Show([insight]);
            AnswerWith(stub, "朋友的意见很好，医生的建议非常重要。");
            var second = stub.Translation.LastIndexOf("建议", StringComparison.Ordinal);
            Assert.False(await ui.Apply(insight, "意见", second, second + 2));
            Assert.Equal(stub.Translation, ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_WordNotNamed_AiIsToldTheSelectedOne(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "совет друга, совет врача" };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var insight = NewInsight("advice", "", "рекомендация");
            ui.Show([insight]);
            AnswerWith(stub, "совет друга, рекомендация врача");
            Assert.True(await ui.Apply(insight, "рекомендация", 13, 18));
            Assert.Equal("совет", stub.LastCurrentPhrase);
            Assert.Equal("совет друга, ⟦совет⟧ врача", stub.LastSpot);
            Assert.True(insight.CanRevertWord);
            Assert.True(await ui.Revert(insight));
            Assert.Equal("совет друга, совет врача", ui.Text());
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task InsightFix_RevertedWordIsGone_TheSameWordOfAnotherInsightIsNotTaken(bool isQuick, bool isDeletedByHand)
    {
        var stub = new InsightFixProvider { Translation = "Его совет и её подсказка" };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var advice = NewInsight("advice", "совет", "рекомендация");
            var tip = NewInsight("tip", "подсказка", "рекомендация");
            ui.Show([advice, tip]);
            AnswerWith(stub, "Его рекомендация и её подсказка");
            Assert.True(await ui.Apply(advice, "рекомендация", 0, 0));
            if (isDeletedByHand) ui.Edit("Его и её подсказка");
            else ui.Edit("Его предложение и её подсказка"); // the other word is renamed by hand
            var answer = isDeletedByHand ? "Его и её рекомендация" : "Его предложение и её рекомендация";
            AnswerWith(stub, answer);
            Assert.True(await ui.Apply(tip, "рекомендация", 0, 0));
            Assert.False(await ui.Revert(advice));
            Assert.Equal(answer, ui.Text());
            Assert.NotNull(ui.Pick()); // asks instead
        });
    }

    [Theory]
    [InlineData("\"совет\" и \"совет\"", "«совет» и «рекомендация»")]
    [InlineData("Дай совет, потом совет", "Дай совет; потом рекомендация")]
    [InlineData("дай  совет и совет", "дай совет и рекомендация")]
    [InlineData("Список:\r\nсовет друга\r\nсовет врача", "Список:\nсовет друга\nрекомендация врача")]
    public void InsightFix_AiChangesPunctuationNearTheChosenWord_IsNotItsReplacement(string text, string answer)
    {
        var target = InsightAiTarget.For(text, NewInsight("advice", "совет"), text.IndexOf("совет", StringComparison.Ordinal));
        Assert.False(target.IsChangedIn(answer, "рекомендация"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Важный совет")]
    public Task InsightFix_WordNotNamed_AiReturnsNothingNew_TheSelectionIsReplaced(string answer)
    {
        var stub = new InsightFixProvider { Translation = "Важный совет", ApplyGate = new() };
        stub.ApplyGate.SetResult(answer);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true, selectionStart: 7, selectionEnd: 12));
            Assert.Equal("Важный рекомендация", vm.OutputText);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_AfterUndo_TheNextVariantGoesToTheSameWord(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
        return WithInsightWindow(isQuick, "совет друга, совет врача", insight, (host, box, pick, text) =>
        {
            ClickOn(host, VariantChip(host));
            ClickWord(host, box, "совет друга, ".Length);
            PressUndo(host, box);
            Assert.Equal("совет друга, совет врача", text());
            ClickOn(host, VariantChip(host, insight.Alternatives[1]));
            Assert.Null(pick());
            Assert.Equal("совет друга, подсказка врача", text());
        });
    }

    // ---- Ctrl+Z ------------------------------------------------------------

    static void PressEscape(Window host)
    {
        if (host.Content is Views.Main.TranslationWorkspace workspace) workspace.TryCancelInsightPick(); // MainWindow does it
        else host.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Settle(host);
    }

    /// <summary>Real keys. In the main window the key reaches the box only when it is focused: MainWindow handles the rest.</summary>
    static void PressUndo(Window host, TextBox box, bool isRedo = false)
    {
        if (host.Content is Views.Main.TranslationWorkspace) box.Focus();
        // the headless platform need not use the keys of the OS it runs on: press what the text box listens for
        var keys = box.GetPlatformSettings()!.HotkeyConfiguration;
        var gesture = (isRedo ? keys.Redo : keys.Undo)[0];
        host.KeyPress(gesture.Key, (RawInputModifiers)gesture.KeyModifiers,
            gesture.Key == Key.Y ? PhysicalKey.Y : PhysicalKey.Z, null);
        Settle(host);
    }

    [AvaloniaTheory]
    [InlineData(false, "рекомендация друга и совет врача", "совет", "рекомендация")] // the same word stands elsewhere
    [InlineData(true, "рекомендация друга и совет врача", "совет", "рекомендация")]
    [InlineData(false, "Это очень важный совет", "очень важный", "важный")] // only deletes
    [InlineData(true, "Это очень важный совет", "очень важный", "важный")]
    [InlineData(false, "Это важный совет", "важный", "очень важный")] // only inserts
    [InlineData(true, "Это важный совет", "важный", "очень важный")]
    [InlineData(false, "Это 😀 совет", "😀", "😁")] // differs in a half of a surrogate pair
    [InlineData(true, "Это 😀 совет", "😀", "😁")]
    public Task InsightFix_UndoAndRedo_FollowTheReplacement(bool isQuick, string translation, string current, string variant)
    {
        var insight = NewInsight("w", current, variant);
        return WithInsightWindow(isQuick, translation, insight, (host, box, pick, text) =>
        {
            box.Focus();
            box.CaretIndex = box.Text!.Length;
            foreach (var letter in "abcd") host.KeyTextInput(letter.ToString());
            Settle(host);
            var typed = text();
            ClickOn(host, VariantChip(host));
            var replaced = text();
            Assert.Equal(typed.Replace(current, variant), replaced);

            PressUndo(host, box);
            Assert.Equal(typed, text()); // only the replacement, not the typing before it
            Assert.False(insight.CanRevertWord);
            PressUndo(host, box, isRedo: true);
            Assert.Equal(replaced, text());
            Assert.True(insight.CanRevertWord);

            ClickOn(host, RestoreButton(host)); // the place is known again
            Assert.Null(pick());
            Assert.Equal(typed, text());
            PressUndo(host, box);
            Assert.Equal(replaced, text());
            Assert.True(insight.CanRevertWord);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Undo_StepsBackThroughSeveralReplacements(bool isQuick)
    {
        var advice = NewInsight("advice", "совет", "рекомендация", "подсказка");
        var opinion = NewInsight("opinion", "мнение", "рекомендация");
        return WithInsightWindow(isQuick, "мнение друга и совет врача", advice, (host, box, _, text) =>
        {
            ShowInsights(box, advice, opinion);
            Settle(host);
            ClickOn(host, VariantChip(host, advice.Alternatives[1]));
            ClickOn(host, VariantChip(host, advice.Alternatives[0]));
            ClickOn(host, VariantChip(host, opinion.Alternatives[0]));
            Assert.Equal("рекомендация друга и рекомендация врача", text());

            PressUndo(host, box);
            Assert.Equal("мнение друга и рекомендация врача", text());
            Assert.Equal(("рекомендация", "мнение"), (advice.Current, opinion.Current));
            PressUndo(host, box);
            Assert.Equal("мнение друга и подсказка врача", text());
            Assert.Equal("подсказка", advice.Current); // the previous variant, not the original
            PressUndo(host, box);
            Assert.Equal("мнение друга и совет врача", text());
            Assert.False(advice.CanRevertWord);
        });
    }

    [Fact]
    public Task InsightFix_TextRestoredByHand_EndsTheEditDespiteAnIdenticalWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "рекомендация друга и совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            vm.OutputText = "рекомендация друга и  врача";
            Assert.True(insight.CanRevertWord);
            TypeAt(vm, "рекомендация друга и ".Length, "совет");
            Assert.False(insight.CanRevertWord);
        });

    [Fact]
    public Task InsightFix_RevertAfterAiAgreement_KeepsTheAdjective()
    {
        var stub = new InsightFixProvider { Translation = "Это важное мнение врача", ApplyGate = new() };
        stub.ApplyGate.SetResult("Это о важной рекомендации врача");
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("opinion", "мнение", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            Assert.Equal("рекомендации", insight.Current);
            vm.OutputText += ".";
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("Это о важной мнение врача.", vm.OutputText);
        });
    }

    [Theory]
    [InlineData("Это важное мнение врача", "Это о важной рекомендации врача", "рекомендация", "рекомендации")]
    [InlineData("Это важное мнение врача", "Это о важной ценной рекомендации врача", "ценная рекомендация", "ценной рекомендации")]
    [InlineData("Это важное мнение врача", "Это о ценной рекомендации врача", "ценная рекомендация", "ценной рекомендации")] // "важное" is replaced
    [InlineData("Он сделал важный шаг", "Он пошёл на важный риск", "идти", null)] // not recognised: nobody else's words
    [InlineData("Дай мне совет", "Это совершенно не то", "совет", null)] // only begins alike
    [InlineData("Дай мнение", "Вот рекомендация и ещё рекомендация", "рекомендация", null)] // written twice
    public void InsightFix_AiAppliedPhrase_HasNoForeignWords(string before, string after, string variant, string? expected)
    {
        var rendered = RenderedIn(before, after, variant);
        Assert.Equal(expected ?? variant, rendered.Text);
        Assert.Equal(expected is null ? null : after.IndexOf(expected, StringComparison.Ordinal), rendered.Start);
    }

    /// <summary>Finds the variant in an answer without knowing which word it replaced.</summary>
    static RenderedVariant RenderedIn(string before, string after, string variant) =>
        InsightAiTarget.For(before, insight: null, start: -1).FindRendered(after, variant);

    [Fact]
    public Task InsightFix_CutAllAndUndo_DoesNotEditTheInsight()
    {
        var stub = new InsightFixProvider { Translation = "Дай совет. Хороший совет ценен" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "хороший совет")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false, outputStart: 4);
            TypeInto(vm, "", vm.OutputText);
            Assert.False(insight!.CanRevertWord);
        });
    }

    [Fact]
    public Task InsightFix_AiReturnsTheSameText_ReplacesTheChosenWord()
    {
        var stub = new InsightFixProvider { Translation = "совет друга, совет врача", ApplyGate = new() };
        stub.ApplyGate.SetResult(stub.Translation);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            var second = "совет друга, ".Length;
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            Assert.False(vm.IsExtraBusy);
            Assert.NotNull(vm.InsightPick); // still waits for the click after the request is over
            Assert.True(await vm.PickInsightPlaceAsync(second));
            Assert.Equal("совет друга, рекомендация врача", vm.OutputText);
        });
    }

    // ---- choosing one of identical words with the mouse -------------------

    static void Settle(Window host)
    {
        host.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    static void ClickAt(Window host, Point at, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        host.MouseMove(at, modifiers);
        host.MouseDown(at, MouseButton.Left, modifiers);
        Settle(host); // the layout may change between press and release
        host.MouseUp(at, MouseButton.Left, modifiers);
        Settle(host);
    }

    static void ClickOn(Window host, Control control) =>
        ClickAt(host, control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), host)!.Value);

    static void ClickWord(Window host, TextBox box, int start, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Assert.True(InsightUnderlineLayer.TryGetLineRects(box, start, 3, host, out var rects));
        ClickAt(host, rects[0].Center, modifiers);
    }

    /// <summary>The first variant of the first word: a chip of the overview card in the main window, a row of the word card
    /// in Quick Translate.</summary>
    static Button VariantChip(Window host) => host is Views.QuickTranslateWindow quick
        ? VariantChip(host, ((QuickTranslateViewModel)quick.DataContext!).Insights[0].Alternatives[0])
        : host.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("quickVariantChip") && b.IsEffectivelyVisible);

    /// <summary>Quick Translate has no list of all words: the card has to be opened for the one in question.</summary>
    static void ShowInQuickCard(Views.QuickTranslateWindow host, WordInsight insight)
    {
        var card = host.FindControl<Views.InsightCard>("InsightCard")!;
        if (!card.IsOpen || !ReferenceEquals(((QuickTranslateViewModel)host.DataContext!).PopoverInsight, insight))
            card.InspectInsightInPopover(insight);
        Settle(host);
    }

    static Button RestoreButton(Window host)
    {
        if (host is not Views.QuickTranslateWindow quick)
            return host.GetVisualDescendants().OfType<IconButton>()
                .First(b => AutomationProperties.GetName(b) == Loc.T("Workspace_RevertWordName") && b.IsEffectivelyVisible);
        var vm = (QuickTranslateViewModel)quick.DataContext!;
        ShowInQuickCard(quick, vm.PopoverInsight is { CanRevertWord: true } shown ? shown : vm.Insights.First(i => i.CanRevertWord));
        return host.GetVisualDescendants().OfType<Button>().First(b => b.Name == "RevertWordButton" && b.IsEffectivelyVisible);
    }

    /// <summary>A replacement by the model, which no click asks for.</summary>
    static void ApplyWithAi(TextBox box, WordInsight insight)
    {
        var text = insight.Alternatives[0].Text;
        _ = box.DataContext is QuickTranslateViewModel quick
            ? quick.ApplyInsightVariantAsync(insight, text, useAi: true)
            : ((TranslateViewModel)box.DataContext!).ApplyInsightVariantAsync(insight, text, useAi: true);
        Settle((Window)TopLevel.GetTopLevel(box)!);
    }

    [ThreadStatic] static InsightFixProvider? lastInsightStub;

    static Task WithInsightWindow(bool isQuick, string translation, WordInsight insight, Action<Window, TextBox, Func<InsightPick?>, Func<string>> body) =>
        WithInsightWindowAsync(isQuick, translation, insight, (host, box, pick, text) =>
        {
            body(host, box, pick, text);
            return Task.CompletedTask;
        });

    static Task WithInsightWindowAsync(bool isQuick, string translation, WordInsight insight,
        Func<Window, TextBox, Func<InsightPick?>, Func<string>, Task> body)
    {
        var stub = new InsightFixProvider { Translation = translation };
        lastInsightStub = stub;
        if (!isQuick)
            return WithInsightMain(stub, async (vm, _) =>
            {
                var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
                var host = new Window { Width = 1000, Height = 900, Content = workspace };
                host.Show();
                try
                {
                    vm.Insights = [insight];
                    vm.InsightsVisible = true;
                    Settle(host);
                    await body(host, workspace.FindControl<TextBox>("OutputBox")!, () => vm.InsightPick, () => vm.OutputText);
                }
                finally { host.Close(); }
            });
        return WithInsightQuick(stub, async vm =>
        {
            var host = new Views.QuickTranslateWindow(vm) { Width = 700, Height = 800 };
            host.Show();
            try
            {
                vm.Insights = [insight];
                Settle(host);
                await body(host, host.FindControl<TextBox>("OutputBox")!, () => vm.InsightPick, () => vm.OutputText);
            }
            finally { host.Close(); }
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Click_VariantThenWord_ReplacesTheClickedWord(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендация");
        return WithInsightWindow(isQuick, "совет друга, совет врача", insight, (host, box, pick, text) =>
        {
            ClickOn(host, VariantChip(host));
            Assert.Equal("совет друга, совет врача", text());
            Assert.Equal(2, pick()!.Places.Count);

            ClickWord(host, box, "совет друга, ".Length);
            Assert.Equal("совет друга, рекомендация врача", text());
            Assert.Null(pick());

            ClickOn(host, RestoreButton(host)); // the place is known: no question
            Assert.Null(pick());
            Assert.Equal("совет друга, совет врача", text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Click_SelectedWordIsReplacedAtOnce(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендация");
        return WithInsightWindow(isQuick, "совет друга, совет врача", insight, (host, box, pick, text) =>
        {
            box.Focus();
            box.SelectionStart = "совет друга, ".Length;
            box.SelectionEnd = box.SelectionStart + "совет".Length;
            Settle(host);
            ClickOn(host, VariantChip(host));
            Assert.Null(pick());
            Assert.Equal("совет друга, рекомендация врача", text());
            Assert.Equal(box.SelectionStart, box.SelectionEnd); // nothing stays selected in the new text
        });
    }

    [AvaloniaTheory]
    [InlineData(false, "elsewhere")]
    [InlineData(true, "elsewhere")]
    [InlineData(false, "escape")]
    [InlineData(true, "escape")]
    [InlineData(false, "typing")]
    [InlineData(true, "typing")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    public Task InsightFix_Click_ChoiceIsCancelled(bool isQuick, string how)
    {
        const string translation = "совет друга, совет врача";
        var insight = NewInsight("advice", "совет", "рекомендация");
        return WithInsightWindow(isQuick, translation, insight, (host, box, pick, text) =>
        {
            ClickOn(host, VariantChip(host));
            Assert.NotNull(pick());
            var expected = translation;
            if (how == "elsewhere") ClickWord(host, box, translation.IndexOf("друга", StringComparison.Ordinal));
            else if (how == "cancel")
                ClickOn(host, host.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && Equals(b.Content, Loc.T("Common_Cancel")) &&
                    b.FindAncestorOfType<Border>()?.Name?.EndsWith("InsightPickBanner", StringComparison.Ordinal) == true));
            else if (how == "typing")
            {
                box.Text = expected = translation + "!";
                Settle(host);
            }
            else if (isQuick)
            {
                host.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Settle(host);
                Assert.True(host.IsVisible); // the first Escape does not close the window
            }
            else Assert.True(((Views.Main.TranslationWorkspace)host.Content!).TryCancelInsightPick()); // MainWindow calls it on Escape
            Settle(host);
            Assert.Null(pick());
            Assert.Equal(expected, text());

            ClickOn(host, VariantChip(host)); // and the next attempt starts anew
            Assert.NotNull(pick());
            ClickOn(host, VariantChip(host)); // also when the banner is already shown
            Assert.NotNull(pick());
            ClickWord(host, box, 0);
            Assert.StartsWith("рекомендация друга, совет врача", text(), StringComparison.Ordinal);
        });
    }

    [AvaloniaFact]
    public Task InsightFix_Click_OverviewRowThenPopoverVariant_AsksWhichWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "совет друга, совет врача" }, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 1000, Height = 900, Content = workspace };
            host.Show();
            try
            {
                var insight = NewInsight("advice", "совет", "рекомендация");
                vm.Insights = [insight];
                workspace.InspectInsightInPopover(insight); // a click on the row: no particular word is meant
                Settle(host);
                ClickOn(host, CardRow(host, insight.Alternatives[0]));
                Settle(host);
                Assert.Equal("совет друга, совет врача", vm.OutputText);
                Assert.NotNull(vm.InsightPick);
                Assert.False(Card(workspace).FindControl<Popup>("WordInsightPopup")!.IsOpen); // it would cover the words

                var box = workspace.FindControl<TextBox>("OutputBox")!;
                ClickWord(host, box, "совет друга, ".Length);
                Assert.Equal("совет друга, рекомендация врача", vm.OutputText);
            }
            finally { host.Close(); }
        });

    [AvaloniaFact]
    public Task InsightFix_CtrlClickOnOneOfIdenticalWords_ReplacesThatWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "совет друга, совет врача" }, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 1000, Height = 900, Content = workspace };
            host.Show();
            try
            {
                var insight = NewInsight("advice", "совет", "рекомендация");
                vm.Insights = [insight];
                Settle(host);
                var box = workspace.FindControl<TextBox>("OutputBox")!;
                box.Focus();
                box.SelectionStart = 0; // an older selection of the other word
                box.SelectionEnd = "совет".Length;
                var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
                ClickWord(host, box, "совет друга, ".Length, modifier);
                Assert.Same(insight, vm.PopoverInsight);
                ClickOn(host, CardRow(host, insight.Alternatives[0]));
                Assert.Equal("совет друга, рекомендация врача", vm.OutputText);
            }
            finally { host.Close(); }
        });

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_MissingWord_DisablesButtons(bool isQuick) =>
        WithInsightWindow(isQuick, "Важный совет врача", NewInsight("advice", "совет", "рекомендация"), (host, box, _, _) =>
        {
            Assert.True(VariantChip(host).IsEffectivelyEnabled);
            box.Text = "Важный врача";
            Settle(host);
            Assert.False(VariantChip(host).IsEffectivelyEnabled);
        });

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Choice_ScrollsToTheWordsAndSurvivesTheWheel(bool isQuick)
    {
        var filler = string.Concat(Enumerable.Repeat("Просто строка.\n", 80));
        var translation = filler + "совет друга.\n" + filler + "совет врача.\n" + filler;
        return WithInsightWindow(isQuick, translation.Trim(), NewInsight("advice", "совет", "рекомендация"), (host, box, pick, text) =>
        {
            var chip = VariantChip(host);
            chip.BringIntoView();
            Settle(host);
            ClickOn(host, chip);
            Assert.NotNull(pick());
            var scroll = box.FindAncestorOfType<ScrollViewer>()!;
            Assert.True(InsightUnderlineLayer.TryGetLineRects(box, filler.Length, 5, scroll, out var rects));
            Assert.InRange(rects[0].Y, 0, scroll.Viewport.Height);

            host.MouseWheel(scroll.TranslatePoint(new Point(40, 40), host)!.Value, new Vector(0, -1));
            Settle(host);
            Assert.NotNull(pick());
            var second = text().LastIndexOf("совет", StringComparison.Ordinal);
            Assert.True(InsightUnderlineLayer.TryGetLineRects(box, second, 5, box, out var secondRects));
            box.BringIntoView(secondRects[0]);
            Settle(host);
            ClickWord(host, box, second);
            Assert.Contains("совет друга", text(), StringComparison.Ordinal);
            Assert.Contains("рекомендация врача", text(), StringComparison.Ordinal);
        });
    }

    static void TypeOver(Window host, TextBox box, int start, int length, string text)
    {
        box.Focus();
        box.SelectionStart = start;
        box.SelectionEnd = start + length;
        host.KeyTextInput(text);
        Settle(host);
    }

    /// <summary>The row of a variant in the open word card.</summary>
    static Button CardRow(Window host, Alternative variant) => host.GetVisualDescendants().OfType<Button>()
        .First(b => ReferenceEquals(b.DataContext, variant) && b.Classes.Contains("insightVariantApply"));

    static Button VariantChip(Window host, Alternative variant)
    {
        if (host is Views.QuickTranslateWindow quick)
            ShowInQuickCard(quick, ((QuickTranslateViewModel)quick.DataContext!).Insights.First(i => i.Alternatives.Contains(variant)));
        return host.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.DataContext, variant) && b.IsEffectivelyVisible);
    }

    static void ShowInsights(TextBox box, params WordInsight[] insights)
    {
        if (box.DataContext is QuickTranslateViewModel quick) quick.Insights = [.. insights];
        else ((TranslateViewModel)box.DataContext!).Insights = [.. insights];
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_RestoringOneWordByHand_LeavesTheOtherInsightOnItsWord(bool isQuick)
    {
        var advice = NewInsight("advice", "совет", "рекомендация", "подсказка");
        var tip = NewInsight("tip", "рекомендация", "указание", "совет");
        return WithInsightWindow(isQuick, "совет и рекомендация", advice, (host, box, _, text) =>
        {
            ShowInsights(box, advice, tip);
            Settle(host);
            ClickOn(host, VariantChip(host, advice.Alternatives[0]));
            Assert.Equal("рекомендация и рекомендация", text());
            TypeOver(host, box, 0, "рекомендация".Length, "совет");
            ClickOn(host, VariantChip(host, tip.Alternatives[0]));
            Assert.Equal("совет и указание", text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_VariantTypedOverOneOfIdenticalWords_LeavesTheOtherInsightAlone(bool isQuick)
    {
        var first = NewInsight("advice", "совет", "рекомендация", "подсказка");
        var second = NewInsight("tip", "совет", "указание", "рекомендация");
        return WithInsightWindow(isQuick, "совет друга, совет врача", first, (host, box, _, text) =>
        {
            ShowInsights(box, first, second);
            Settle(host);
            TypeOver(host, box, 0, "совет".Length, "рекомендация");
            ClickOn(host, VariantChip(host, second.Alternatives[0]));
            Assert.Equal("рекомендация друга, указание врача", text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)] // caret + Ctrl+I
    [InlineData(true)] // Ctrl+click
    public Task InsightFix_AfterOpeningOneOfIdenticalWords_TheOtherOpensToo(bool byClick)
    {
        var insight = NewInsight("advice", "совет", "рекомендация");
        var second = "совет друга, ".Length;
        return WithInsightMain(new InsightFixProvider { Translation = "совет друга, совет врача" }, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 1000, Height = 900, Content = workspace };
            host.Show();
            try
            {
                vm.Insights = [insight];
                Settle(host);
                var box = workspace.FindControl<TextBox>("OutputBox")!;
                var popup = Card(workspace).FindControl<Popup>("WordInsightPopup")!;
                async Task Open(int start)
                {
                    var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
                    if (byClick) ClickWord(host, box, start, modifier);
                    else
                    {
                        workspace.TryCloseWordInsightPopover();
                        Settle(host);
                        box.Focus();
                        box.CaretIndex = start + 2;
                        await workspace.TriggerInsightsShortcutAsync();
                        Settle(host);
                    }
                    Assert.True(popup.IsOpen);
                    Assert.Equal(start, insight.OutputStart);
                }
                await Open(second);
                await Open(0); // also while the first popover is still open
                ClickOn(host, CardRow(host, insight.Alternatives[0]));
                Assert.Equal("рекомендация друга, совет врача", vm.OutputText);
            }
            finally { host.Close(); }
        });
    }

    [AvaloniaFact]
    public Task InsightFix_AfterThePopoverIsClosed_TheCardAsksWhichWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "совет друга, совет врача" }, (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 1000, Height = 900, Content = workspace };
            host.Show();
            try
            {
                vm.Insights = [NewInsight("advice", "совет", "рекомендация")];
                Settle(host);
                var box = workspace.FindControl<TextBox>("OutputBox")!;
                ClickWord(host, box, "совет друга, ".Length, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
                Assert.True(workspace.TryCloseWordInsightPopover());
                vm.InsightsVisible = true;
                Settle(host);
                ClickOn(host, VariantChip(host));
                Assert.NotNull(vm.InsightPick);
                Assert.Equal("совет друга, совет врача", vm.OutputText);
            }
            finally { host.Close(); }
            return Task.CompletedTask;
        });

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_WordNotNamedByTheModel_IsTakenOnlyFromAWholeWordSelection(bool isQuick)
    {
        var insight = NewInsight("advice", "", "рекомендация");
        return WithInsightWindow(isQuick, "Важный совет врача", insight, (host, box, _, text) =>
        {
            foreach (var length in new[] { "сове".Length, "совет".Length })
            {
                Assert.Equal("Важный совет врача", text());
                box.Focus();
                box.SelectionStart = "Важный ".Length;
                box.SelectionEnd = box.SelectionStart + length;
                Settle(host);
                ClickOn(host, VariantChip(host));
            }
            Assert.Equal("Важный рекомендация врача", text());
        });
    }

    [Fact]
    public Task InsightFix_LookupReturnsAnotherForm_TheSelectedWordIsReplaced()
    {
        var stub = new InsightFixProvider { Translation = "Нет совета врача" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендации")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендации")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = await vm.InsightsForPhraseAsync("совета", fromOutput: true, openCard: false, outputStart: 4);
            Assert.False(insight!.IsMissing);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендации"));
            Assert.Equal("Нет рекомендации врача", vm.OutputText);
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("Нет совета врача", vm.OutputText);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_UndoWhileAiRewrites_IsNotOverwritten(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Важный совет", ApplyGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        async Task Check(Window host, TextBox box, Func<Task<bool>> apply)
        {
            Settle(host);
            box.Focus();
            box.CaretIndex = box.Text!.Length;
            host.KeyTextInput("!");
            Settle(host);
            Assert.Equal("Важный совет!", box.Text);
            var pending = apply();
            Assert.True(box.IsReadOnly);
            box.Undo();
            Settle(host);
            Assert.Equal("Важный совет", box.Text); // Avalonia undoes even in a read-only box
            stub.ApplyGate!.SetResult("Важная рекомендация!");
            Assert.False(await pending);
            Assert.Equal("Важный совет", box.Text);
        }
        var insight = NewInsight("advice", "совет", "рекомендация");
        if (isQuick)
            return WithInsightQuick(stub, async vm =>
            {
                var host = new Views.QuickTranslateWindow(vm) { Width = 700, Height = 800 };
                host.Show();
                try
                {
                    vm.Insights = [insight];
                    await Check(host, host.FindControl<TextBox>("OutputBox")!, () => vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
                }
                finally { host.Close(); }
            });
        return WithInsightMain(stub, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 1000, Height = 900, Content = workspace };
            host.Show();
            try
            {
                vm.Insights = [insight];
                await Check(host, workspace.FindControl<TextBox>("OutputBox")!, () => vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            }
            finally { host.Close(); }
        });
    }

    // ---- 6-7. word boundaries and capitals --------------------------------

    [Theory]
    [InlineData("You can't rush, but you can try", "can", "may", "You can't rush, but you may try")]
    [InlineData("We’ll see if we go", "we", "they", "We’ll see if they go")]
    [InlineData("The dog's tail", "dog", "cat", "The cat's tail")]
    [InlineData("Je bois l'eau", "eau", "eau fraîche", "Je bois l'eau fraîche")]
    [InlineData("the 'can' word", "can", "may", "the 'may' word")]
    [InlineData("Well, I think so", "I think", "it seems", "Well, it seems so")]
    [InlineData("Yes. I think so", "I think", "it seems", "Yes. It seems so")]
    [InlineData("Yes\n- I think so", "I think", "it seems", "Yes\n- It seems so")]
    [InlineData("He said \"Good idea\"", "Good", "nice", "He said \"Nice idea\"")]
    [InlineData("Das alte Haus steht", "Haus", "gebäude", "Das alte gebäude steht")]
    public void InsightFix_LocalApply_RespectsWordEdgesAndSentenceStart(string text, string current, string variant, string expected)
    {
        Assert.True(InsightMatcher.TryApplyVariant(text, NewInsight("w", current, variant), variant, 0, 0, out var result));
        Assert.Equal(expected, result.UpdatedText);
    }

    // ---- found by the third review ------------------------------------------

    [Fact]
    public Task InsightFix_AllInsightsOpenedAfterALookup_TypingKeepsTheEditRevertible()
    {
        var stub = new InsightFixProvider { Translation = "He often works late." };
        stub.InsightResults.Enqueue([NewInsight("oft", "often", "usually")]);
        stub.InsightResults.Enqueue([NewInsight("oft", "often", "usually"), NewInsight("spät", "late", "long")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            Assert.NotNull(await vm.InsightsForPhraseAsync("often", fromOutput: true, openCard: false, outputStart: 3));
            await vm.InsightsAsync();
            var insight = vm.Insights.First(i => i.Word == "oft");
            Assert.Same(insight, vm.PopoverInsight);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "usually"));
            vm.OutputText += "x";
            vm.OutputText = "He usually works late.";
            Assert.Equal("usually", insight.Current);
            Assert.True(insight.CanRevertWord);
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.Equal("He often works late.", vm.OutputText);
        });
    }

    /// <summary>Translates in Quick Translate, runs <paramref name="edit"/> there, presses "Open in main" and hands over the
    /// same values as QuickTranslateCoordinator.</summary>
    static Task WithInsightsOpenedInMain(InsightFixProvider stub,
        Func<QuickTranslateViewModel, Task> edit, Func<TranslateViewModel, Task> body) => WithTempHomeAsync(async home =>
    {
        var settings = InsightFixSettings();
        var history = new History(home);
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        var speech = new InsightsTestProvider();
        using var main = new TranslateViewModel(new SettingsService(settings), history, coordinator, speech, speech,
            new MicrophoneRecorder(), new FakePlayer());
        using var quick = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history);
        quick.SourceText = "Important advice";
        Assert.True(await quick.TranslateAsync());
        await edit(quick);
        var isOpened = false;
        quick.OpenInMainRequested += (source, from, to, entry) =>
        {
            Assert.NotNull(entry);
            main.LoadFromQuickTranslate(source, from, to, entry, insightsOverride: quick.Insights);
            isOpened = true;
        };
        quick.OpenInMainCommand.Execute(null);
        Assert.True(isOpened);
        Assert.Equal(quick.OutputText, main.OutputText);
        await body(main);
    });

    [Fact]
    public Task InsightFix_OpenInMain_RevertRestoresTheExactText()
    {
        var stub = new InsightFixProvider { Translation = "Это большой дом." };
        return WithInsightsOpenedInMain(stub, async quick =>
        {
            var insight = NewInsight("house", "дом", "изба");
            quick.Insights = [insight];
            AnswerWith(stub, "Это большая изба.");
            Assert.True(await quick.ApplyInsightVariantAsync(insight, "изба", useAi: true));
        }, async main =>
        {
            var insight = Assert.Single(main.Insights);
            Assert.True(await main.RevertInsightWordAsync(insight));
            Assert.Equal("Это большой дом.", main.OutputText);
            Assert.False(insight.CanRevertWord);
            Assert.Equal(1, stub.ApplyCalls);
        });
    }

    [Fact]
    public Task InsightFix_OpenInMain_EqualInsightsKeepTheirOwnTexts()
    {
        var stub = new InsightFixProvider { Translation = "совет друга, совет врача" };
        return WithInsightsOpenedInMain(stub, async quick =>
        {
            var first = NewInsight("advice", "совет", "подсказка");
            var second = NewInsight("advice", "совет", "подсказка");
            quick.Insights = [first, second];
            Assert.True(await quick.ApplyInsightVariantAsync(first, "подсказка", selectionStart: 0, selectionEnd: 5));
            Assert.True(await quick.ApplyInsightVariantAsync(second, "подсказка", selectionStart: 17, selectionEnd: 22));
            Assert.Equal("подсказка друга, подсказка врача", quick.OutputText);
        }, async main =>
        {
            Assert.True(await main.RevertInsightWordAsync(main.Insights[1]));
            Assert.Equal("подсказка друга, совет врача", main.OutputText);
            Assert.True(await main.RevertInsightWordAsync(main.Insights[0]));
            Assert.Equal("совет друга, совет врача", main.OutputText);
        });
    }

    [Theory]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "undo")]
    [InlineData(true, "undo")]
    [InlineData(false, "revert")]
    [InlineData(true, "revert")]
    [InlineData(false, "revert after an edit")]
    [InlineData(true, "revert after an edit")]
    public Task InsightFix_WordNotNamed_AWrongSelectionIsForgotten(bool isQuick, string how)
    {
        const string text = "Важный совет врача";
        const string wrong = "Важный совет рекомендация";
        var stub = new InsightFixProvider { Translation = text };
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var insight = NewInsight("advice", "", "рекомендация");
            ui.Show([insight]);
            if (how == "cancel")
            {
                stub.ApplyGate = new();
                stub.ApplyGate.SetCanceled();
                Assert.False(await ui.Apply(insight, "рекомендация", 13, 18));
            }
            else
            {
                AnswerWith(stub, wrong);
                Assert.True(await ui.Apply(insight, "рекомендация", 13, 18));
                if (how == "undo")
                {
                    ui.Edit(text);
                    ui.Edit(wrong); // redo
                    Assert.True(insight.CanRevertWord);
                    ui.Edit(text);
                }
                else
                {
                    if (how == "revert after an edit") ui.Edit(wrong + "!");
                    Assert.True(await ui.Revert(insight));
                    if (how == "revert after an edit") ui.Edit(text);
                }
            }
            Assert.Equal(text, ui.Text());
            Assert.False(insight.CanRevertWord);
            Assert.False(await ui.Apply(insight, "рекомендация", 0, 0, false)); // nothing is selected
            Assert.Equal(text, ui.Text());
            stub.ApplyGate = null;
            Assert.True(await ui.Apply(insight, "рекомендация", 7, 12));
            Assert.Equal("Важный рекомендация врача", ui.Text());
            Assert.True(await ui.Revert(insight));
            Assert.Equal(text, ui.Text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_VariantNotFoundInTheAiAnswer_CanStillBeReverted(bool isQuick)
    {
        var insight = NewInsight("child", "малыша", "ребёнок");
        return WithInsightWindow(isQuick, "Там два малыша.", insight, (host, box, _, text) =>
        {
            AnswerWith(lastInsightStub!, "Там двое детей.");
            ApplyWithAi(box, insight);
            Assert.Equal("Там двое детей.", text());
            Assert.True(insight.IsMissing);
            Assert.True(RestoreButton(host).IsEffectivelyEnabled);

            box.Text = "Там двое детей!"; // the exact text is no longer known, and there is no word to replace
            Settle(host);
            Assert.True(insight.NeedsAiToRevert);
            Assert.True(RestoreButton(host).IsEffectivelyEnabled); // only the model can do it
            box.Text = "Там двое детей.";
            Settle(host);
            ClickOn(host, RestoreButton(host));
            Assert.Equal("Там два малыша.", text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false, "One often.\r\nTwo late.", "One usually.\nTwo late.")]
    [InlineData(true, "One often.\r\nTwo late.", "One usually.\nTwo late.")]
    [InlineData(false, "One often.\nTwo late.", "One usually.\r\nTwo late.")]
    [InlineData(true, "One often.\nTwo late.", "One usually.\r\nTwo late.")]
    [InlineData(false, "One often.\r\nTwo late.\r\nThree.", "One usually.\nTwo late.\nThree.")]
    [InlineData(true, "One often.\r\nTwo late.\r\nThree.", "One usually.\nTwo late.\nThree.")]
    public Task InsightFix_AiChangesLineBreaks_UndoStillWorks(bool isQuick, string before, string answer)
    {
        var insight = NewInsight("w", "often", "usually");
        return WithInsightWindow(isQuick, "One often.", insight, (host, box, _, text) =>
        {
            box.Text = before;
            Settle(host);
            AnswerWith(lastInsightStub!, answer);
            ApplyWithAi(box, insight);
            Assert.Equal(answer, text());
            PressUndo(host, box);
            Assert.Equal(before, text());
            PressUndo(host, box, isRedo: true);
            Assert.Equal(answer, text());
            ClickOn(host, RestoreButton(host));
            Assert.Equal(before, text());
        });
    }

    // ---- punctuation selected with the word; repeated scan ------------------

    [Theory]
    [InlineData("совета,", "совета")]
    [InlineData("«совет».", "совет")]
    [InlineData("важный совет!", "важный совет")]
    [InlineData("don't,", "don't")]
    [InlineData("т.е.", "т.е.")]
    [InlineData("2.0,", "2.0")]
    [InlineData("план (важный)", "план (важный)")]
    [InlineData("план (важный),", "план (важный)")]
    [InlineData("«Да» и «нет»", "«Да» и «нет»")]
    [InlineData(" , ", ",")]
    [InlineData(null, "")]
    public void InsightFix_SelectedPhrase_IsLookedUpWithoutPunctuationAroundIt(string? selection, string expected) =>
        Assert.Equal(expected, InsightMatcher.TrimSelectedPhrase(selection));

    [Theory]
    [InlineData(false, "Без совета, увы", "совета,", "совета", "помощи", "Без помощи, увы")]
    [InlineData(true, "Без совета, увы", "совета,", "совета", "помощи", "Без помощи, увы")]
    [InlineData(false, "Без совета, увы", "совета,", "совет", "помощи", "Без помощи, увы")] // the model names another form
    [InlineData(true, "Без совета, увы", "совета,", "совет", "помощи", "Без помощи, увы")]
    [InlineData(false, "Нужен «совет».", "«совет».", "совет", "ответ", "Нужен «ответ».")]
    [InlineData(true, "Нужен «совет».", "«совет».", "совет", "ответ", "Нужен «ответ».")]
    public Task InsightFix_WordSelectedWithPunctuation_LeavesItInTheText(
        bool isQuick, string text, string selection, string named, string variant, string expected)
    {
        var stub = new InsightFixProvider { Translation = text };
        stub.InsightResults.Enqueue([NewInsight("w", named, variant)]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            var start = text.IndexOf(selection);
            await ui.LookUp(selection, start);
            var insight = Assert.Single(ui.Insights());
            Assert.True(await ui.Apply(insight, variant, start, start + selection.Length, false));
            Assert.Equal(expected, ui.Text());
            ui.Edit(expected + "!"); // now the exact text before the replacement cannot be put back
            Assert.True(await ui.Revert(insight));
            Assert.Equal(text + "!", ui.Text());
        });
    }

    [Theory]
    [InlineData("совета,", "совета,", "помощи", "совета", "совета", "помощи")]
    [InlineData("совета,", "совета,", "помощи,", "совета", "совета", "помощи")]
    [InlineData("помощи,", "совета,", "помощи,", "помощи", "совета", "помощи")] // replaced by the AI
    [InlineData("помощи", "совета,", "помощи", "помощи", "совета,", "помощи")] // the comma was lost: a revert returns it
    [InlineData("Dr.", "Dr.", "Doctor", "Dr.", "Dr.", "Doctor")]
    [InlineData("Vraiment ?", "Vraiment ?", "Sérieusement ?", "Vraiment", "Vraiment", "Sérieusement")]
    [InlineData("чёрта?!", "чёрта?!", "дьявола?", "чёрта?!", "чёрта?!", "дьявола?")] // the variant changes the marks
    [InlineData("Привет!", "Привет!", "Добрый день.", "Привет!", "Привет!", "Добрый день.")]
    [InlineData("Например,", "Например,", "К примеру:", "Например,", "Например,", "К примеру:")]
    public void InsightFix_InsightSavedWithAComma_IsReadWithoutIt(
        string current, string original, string variant, string expectedCurrent, string expectedOriginal, string expectedVariant)
    {
        var saved = NewInsight("w", current, variant);
        saved.Original = original;
        saved.ActiveVariant = variant;
        var insight = Assert.Single(SavedByAnOlderVersion(saved, output: "").Insights);
        Assert.Equal(expectedCurrent, insight.Current);
        Assert.Equal(expectedOriginal, insight.Original);
        Assert.Equal(expectedVariant, insight.ActiveVariant);
        Assert.Equal(expectedVariant, insight.Alternatives[0].Text);
    }

    [Theory]
    [InlineData("Жду совета.", "совета.", "помощи", "Жду помощи.")]
    [InlineData("Жду совета.\nОна ушла", "совета.", "помощи.", "Жду помощи.\nОна ушла")]
    [InlineData("Жду совета. Она ушла", "совета.", "помощи", "Жду помощи. Она ушла")]
    [InlineData("Жду совета... Она ушла", "совета...", "помощи", "Жду помощи... Она ушла")]
    [InlineData("Жду совета… Она ушла", "совета…", "помощи", "Жду помощи… Она ушла")]
    [InlineData("给他建议。", "建议。", "意见", "给他意见。")]
    [InlineData("Pens, etc.", "etc.", "and so on", "Pens, and so on.")]
    [InlineData("Then Dr. Smith came", "Dr.", "Doctor", "Then Doctor Smith came")]
    [InlineData("Он в г. Москва", "г.", "городе", "Он в городе Москва")]
    [InlineData("Ручки и т. д. лежат", "и т. д.", "и прочее", "Ручки и прочее лежат")]
    [InlineData("Мы пишем на .NET давно", ".NET", "дотнете", "Мы пишем на дотнете давно")]
    [InlineData("Дай «совет» ей", "«совет»", "помощь", "Дай «помощь» ей")]
    [InlineData("Дай «совет» ей", "«совет»", "«помощь»", "Дай «помощь» ей")]
    [InlineData("Дай «совет» ей", "«совет»", "\"помощь\"", "Дай \"помощь\" ей")]
    [InlineData("Дай «совет», и всё", "«совет»,", "помощь", "Дай «помощь», и всё")]
    [InlineData("Дай «совет», и всё", "«совет»,", "«помощь»", "Дай «помощь», и всё")]
    [InlineData("Он ждёт «совета.» Она ушла", "«совета.»", "помощи", "Он ждёт «помощи.» Она ушла")]
    [InlineData("Un « conseil » utile", "« conseil »", "avis", "Un « avis » utile")]
    [InlineData("Дай (совет) ей", "(совет)", "помощь", "Дай (помощь) ей")]
    [InlineData("Вот «план» и «совет» тут", "«план» и «совет»", "планы", "Вот планы тут")]
    [InlineData("See the plan (draft) here", "plan (draft)", "draft", "See the draft here")]
    [InlineData("It weighs approx. 5 kg", "approx.", "about", "It weighs about 5 kg")]
    [InlineData("It is heavy (5 kg approx.)", "approx.", "or so", "It is heavy (5 kg or so)")]
    [InlineData("Дай ‘совет’ ей", "‘совет’", "помощь", "Дай ‘помощь’ ей")]
    [InlineData("Say “don't” now", "“don't”", "never", "Say “never” now")]
    [InlineData("It is the dogs' food", "dogs'", "pet", "It is the pet food")]
    [InlineData("看《建议》吧", "《建议》", "意见", "看《意见》吧")]
    [InlineData("建议：好", "建议：", "意见", "意见：好")]
    public void InsightFix_InsightSavedWithADotOrQuotes_LeavesThemInTheText(
        string output, string current, string variant, string expected)
    {
        var saved = NewInsight("w", current, variant);
        saved.Original = current;
        var insight = Assert.Single(SavedByAnOlderVersion(saved, output).Insights);
        Assert.True(InsightMatcher.TryApplyVariant(output, insight, insight.Alternatives[0].Text, 0, 0, out var result));
        Assert.Equal(expected, result.UpdatedText);
    }

    [Fact]
    public void InsightFix_InsightSavedByThisVersion_IsReadAsItWas()
    {
        var saved = NewInsight("Yahoo", "Yahoo!", "Google");
        saved.Original = "Yahoo!";
        Assert.Equal("Yahoo!", Assert.Single(new HistoryEntry { Output = "Try Yahoo! now", Insights = [saved] }.Insights).Current);
    }

    static HistoryEntry SavedByAnOlderVersion(WordInsight insight, string output) =>
        new() { Output = output, InsightsJson = JsonSerializer.Serialize(new[] { insight }) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_AbbreviationNamedWithItsDot_IsReplacedWithTheDot(bool isQuick)
    {
        Assert.Contains("\"current\" includes that dot", Prompts.InsightsSystem("ru", "en", new InsightRequestOptions(FocusPhrase: "Dr")));
        var stub = new InsightFixProvider { Translation = "Dr. Smith came" };
        stub.InsightResults.Enqueue([NewInsight("доктор", "Dr.", "Doctor")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.LookUp("Dr.", 0);
            Assert.True(await ui.Apply(ui.Insights()[0], "Doctor", 0, 3, false));
            Assert.Equal("Doctor Smith came", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_ShortWordSelectedWithQuotes_IsTheOneReplaced(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "я и «я»" };
        stub.InsightResults.Enqueue([NewInsight("I", "я", "мы")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.LookUp("я", 0);
            await ui.LookUp("«я»", 4);
            Assert.True(await ui.Apply(ui.Insights()[0], "мы", 0, 0, false)); // the selection is gone
            Assert.Equal("я и «мы»", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_KeepsBothOfTwoIdenticalEdits(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "совет и совет" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "помощь")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "помощь")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "помощь", "подсказка")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.LookUp("совет", 0);
            Assert.True(await ui.Apply(ui.Insights()[0], "помощь", 0, 5, false));
            await ui.LookUp("совет", 9);
            Assert.True(await ui.Apply(ui.Insights()[0], "помощь", 9, 14, false));
            ui.Edit("помощь и помощь!"); // the places of the edited words are no longer known
            await ui.Refresh();
            Assert.Equal(2, ui.Insights().Count(i => i.CanRevertWord));
            Assert.All(ui.Insights(), i => Assert.Contains(i.Alternatives, a => a.Text == "подсказка"));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task InsightFix_Refresh_KeepsOnlyTheEditedWords(bool isQuick, bool isEditedWordFoundAgain)
    {
        var stub = new InsightFixProvider { Translation = "Важный совет и план" };
        var important = NewInsight("important", "Важный", "Ценный");
        var adviceAgain = NewInsight("advice", "рекомендация", "подсказка");
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация"), NewInsight("plan", "план", "замысел")]);
        stub.InsightResults.Enqueue(isEditedWordFoundAgain ? [important, adviceAgain] : [important]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            await ui.Refresh();
            Assert.Equal(2, stub.InsightsCalls);
            Assert.Equal(["important", "advice"], ui.Insights().Select(i => i.Word));
            Assert.Equal(isEditedWordFoundAgain, ui.Insights()[1].Alternatives.Exists(a => a.Text == "подсказка"));
            Assert.True(await ui.Revert(ui.Insights()[1]));
            Assert.Equal("Важный совет и план", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_FollowsAWordCorrectedByHand(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Дай совет" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "рекомендацию", "подсказку")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            ui.Edit("Дай рекомендацию");
            await ui.Refresh();
            var insight = Assert.Single(ui.Insights());
            Assert.Contains(insight.Alternatives, a => a.Text == "подсказку");
            ui.Edit("Дай рекомендация"); // undo and redo
            ui.Edit("Дай рекомендацию");
            Assert.True(await ui.Revert(insight));
            Assert.Equal("Дай совет", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_FirstScan_FollowsAWordCorrectedByHand(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Дай совет" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "рекомендацию", "подсказку")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.LookUp("совет", 4);
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            ui.Edit("Дай рекомендацию");
            await ui.Scan();
            Assert.Equal(2, stub.InsightsCalls);
            Assert.True(await ui.Revert(Assert.Single(ui.Insights())));
            Assert.Equal("Дай совет", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_FirstScan_KeepsBothOfTwoIdenticalEdits(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "совет и совет" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "помощь")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "помощь")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "помощь", "подсказка")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.LookUp("совет", 0);
            Assert.True(await ui.Apply(ui.Insights()[0], "помощь", 0, 5, false));
            await ui.LookUp("совет", 9);
            Assert.True(await ui.Apply(ui.Insights()[0], "помощь", 9, 14, false));
            ui.Edit("помощь и помощь!");
            await ui.Scan();
            Assert.Equal(3, stub.InsightsCalls);
            Assert.Equal(2, ui.Insights().Count(i => i.CanRevertWord));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_FollowsTheCorrectedWordNotASimilarOne(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Дай совет с рекомендациями" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация")]);
        stub.InsightResults.Enqueue(
            [NewInsight("advice", "рекомендациями", "подсказками"), NewInsight("advice", "рекомендацию", "подсказку")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            ui.Edit("Дай рекомендацию с рекомендациями");
            await ui.Refresh();
            Assert.Equal(2, ui.Insights().Count);
            Assert.True(await ui.Revert(ui.Insights().Single(i => i.CanRevertWord)));
            Assert.Equal("Дай совет с рекомендациями", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_FollowsACorrectionMadeBeforeAnotherReplacement(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Дай совет и план" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация"), NewInsight("plan", "план", "замысел")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "рекомендацию", "подсказку")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            var (advice, plan) = (ui.Insights()[0], ui.Insights()[1]);
            Assert.True(await ui.Apply(advice, "рекомендация", 0, 0, false));
            ui.Edit("Дай рекомендацию и план");
            Assert.True(await ui.Apply(plan, "замысел", 0, 0, false));
            await ui.Refresh();
            Assert.Equal(2, ui.Insights().Count);
            Assert.True(await ui.Revert(ui.Insights().Single(i => i.Word == "advice")));
            Assert.Equal("Дай совет и замысел", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_DoesNotTakeAnotherEditedWordForTheCorrectedOne(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Нет совета. Дай наставление" };
        stub.InsightResults.Enqueue(
            [NewInsight("advice", "совета", "рекомендация"), NewInsight("advice", "наставление", "рекомендацию")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "рекомендацию", "подсказку")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            var (first, second) = (ui.Insights()[0], ui.Insights()[1]);
            Assert.True(await ui.Apply(first, "рекомендация", 0, 0, false));
            ui.Edit("Нет рекомендации. Дай наставление");
            Assert.True(await ui.Apply(second, "рекомендацию", 0, 0, false));
            await ui.Refresh();
            Assert.False(await ui.Revert(ui.Insights().Single(i => i.Original == "совета")));
            Assert.True(await ui.Revert(ui.Insights().Single(i => i.Original == "наставление")));
            Assert.Equal("Нет рекомендации. Дай наставление", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_DoesNotTakeAnotherWordForADeletedOne(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Дай совет. Жду рекомендацию" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "рекомендацию", "подсказку")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            ui.Edit("Жду рекомендацию"); // the replaced word is deleted, this one was there before
            await ui.Refresh();
            var insight = Assert.Single(ui.Insights());
            Assert.Equal("рекомендацию", insight.Current);
            Assert.False(insight.CanRevertWord);
        });
    }

    [Theory]
    [InlineData(false, "Дай совет и план", "совет", "рекомендация", "Дай план")]
    [InlineData(true, "Дай совет и план", "совет", "рекомендация", "Дай план")]
    [InlineData(false, "给他建议和计划", "建议", "意见", "给他计划")]
    [InlineData(true, "给他建议和计划", "建议", "意见", "给他计划")]
    public Task InsightFix_Refresh_RemovesAnEditedWordDeletedFromTheText(
        bool isQuick, string translation, string current, string variant, string withoutWord)
    {
        var stub = new InsightFixProvider { Translation = translation };
        stub.InsightResults.Enqueue([NewInsight("advice", current, variant)]);
        stub.InsightResults.Enqueue([NewInsight("plan", "", "idea")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], variant, 0, 0, false));
            ui.Edit(withoutWord);
            await ui.Refresh();
            Assert.Equal("plan", Assert.Single(ui.Insights()).Word);
        });
    }

    [Theory]
    [InlineData(false, "мой совет", "мою рекомендацию", "Жду моей рекомендации")]
    [InlineData(true, "мой совет", "мою рекомендацию", "Жду моей рекомендации")]
    [InlineData(false, "мой совет", "хороший ответ", "Жду хороший быстрый ответ")]
    [InlineData(true, "мой совет", "хороший ответ", "Жду хороший быстрый ответ")]
    public Task InsightFix_Refresh_KeepsAnEditedPhraseCorrectedByHand(bool isQuick, string current, string variant, string corrected)
    {
        var stub = new InsightFixProvider { Translation = "Жду " + current };
        stub.InsightResults.Enqueue([NewInsight("my advice", current, variant)]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], variant, 0, 0, false));
            ui.Edit(corrected);
            await ui.Refresh();
            Assert.True(Assert.Single(ui.Insights()).CanRevertWord);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_KeepsAWordTheAiHasWrittenInAnotherForm(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Er kontaktiert mich morgen" };
        stub.InsightResults.Enqueue([NewInsight("contacts", "kontaktiert", "anrufen")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            AnswerWith(stub, "Er ruft mich morgen an");
            Assert.True(await ui.Apply(ui.Insights()[0], "anrufen", 0, 0, true));
            ui.Edit("Er ruft mich morgen an.");
            await ui.Refresh();
            Assert.True(Assert.Single(ui.Insights()).CanRevertWord);
        });
    }

    [Fact]
    public Task InsightFix_PopoverOpenedDuringARefresh_RevertsTheWordItWasOpenedFor()
    {
        const string bothReplaced = "My recommendation is short, this recommendation is free";
        var stub = new InsightFixProvider { Translation = "My advice is short, this tip is free" };
        stub.InsightResults.Enqueue(
            [NewInsight("совет", "advice", "recommendation"), NewInsight("совет", "tip", "recommendation")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            await vm.InsightsAsync();
            var (first, second) = (vm.Insights[0], vm.Insights[1]);
            Assert.True(await vm.ApplyInsightVariantAsync(first, "recommendation", false));
            Assert.True(await vm.ApplyInsightVariantAsync(second, "recommendation", false));
            stub.InsightsGate = new TaskCompletionSource<List<WordInsight>>();
            var refresh = vm.RefreshInsightsAsync();
            await vm.InsightsForPhraseAsync("recommendation", fromOutput: true, openCard: false,
                outputStart: bothReplaced.LastIndexOf("recommendation", StringComparison.Ordinal));
            stub.InsightsGate.SetResult([NewInsight("совет", "recommendation", "hint")]);
            await refresh;

            Assert.True(await vm.RevertInsightWordAsync(vm.PopoverInsight, fromPopover: true));
            Assert.Equal("My recommendation is short, this tip is free", vm.OutputText);
        });
    }

    [Fact]
    public Task InsightFix_VariantAppliedFromAPopoverOpenedDuringARefresh_IsKeptInTheList()
    {
        var stub = new InsightFixProvider { Translation = "совет и совет" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "помощь")]);
        return WithInsightMain(stub, async (vm, _) =>
        {
            await vm.InsightsAsync();
            stub.InsightsGate = new TaskCompletionSource<List<WordInsight>>();
            var refresh = vm.RefreshInsightsAsync();
            await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false, outputStart: 8);
            stub.InsightsGate.SetResult([NewInsight("advice", "совет", "подсказку")]);
            await refresh;

            Assert.True(await vm.ApplyInsightVariantAsync(vm.PopoverInsight, "подсказку", false, fromPopover: true));
            Assert.Equal("совет и подсказку", vm.OutputText);
            Assert.True(Assert.Single(vm.Insights).CanRevertWord);
            Assert.True(Assert.Single(vm.History.Current!.Insights).CanRevertWord);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_AsksWhenTheCorrectedWordMayBeAnotherOne(bool isQuick)
    {
        const string corrected = "Дай рекомендацию. Жду рекомендацию";
        var stub = new InsightFixProvider { Translation = "Дай совет. Жду рекомендацию" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация")]);
        stub.InsightResults.Enqueue([NewInsight("advice", "рекомендацию", "подсказку")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            ui.Edit(corrected);
            await ui.Refresh();
            Assert.False(await ui.Revert(Assert.Single(ui.Insights())));
            Assert.NotNull(ui.Pick());
            Assert.Equal(corrected, ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_Refresh_KeepsAMissingWordRevertibleWithAi(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Дай совет" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация")]);
        stub.InsightResults.Enqueue([NewInsight("give", "Дай", "Подай")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            ui.Edit("Дай рекомендацию"); // now only the AI can place the original word
            await ui.Refresh();
            AnswerWith(stub, "Дай совет");
            Assert.True(await ui.Revert(ui.Insights().Single(i => i.CanRevertWord)));
            Assert.Equal("Дай совет", ui.Text());
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task InsightFix_RefreshFails_NothingIsLost(bool isQuick, bool isCancelled)
    {
        var stub = new InsightFixProvider { Translation = "Важный совет и план" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация"), NewInsight("plan", "план", "замысел")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            stub.InsightsError = isCancelled ? new OperationCanceledException() : new HttpRequestException("offline");
            await ui.Refresh();
            Assert.Equal(["advice", "plan"], ui.Insights().Select(i => i.Word));
            Assert.True(ui.Insights()[0].CanRevertWord);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_ScanAfterAFailedRefresh_KeepsTheEditedWord(bool isQuick)
    {
        var stub = new InsightFixProvider { Translation = "Важный совет и план" };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендация"), NewInsight("plan", "план", "замысел")]);
        stub.InsightResults.Enqueue([NewInsight("important", "Важный", "Ценный")]);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            await ui.Scan();
            Assert.True(await ui.Apply(ui.Insights()[0], "рекомендация", 0, 0, false));
            stub.InsightsError = new HttpRequestException("offline");
            await ui.Refresh();
            stub.InsightsError = null;
            await ui.Scan(); // after an error the main button asks again
            Assert.Equal(["important", "advice"], ui.Insights().Select(i => i.Word));
            Assert.True(ui.Insights()[1].CanRevertWord);
        });
    }

    // ---- 8. more variants -------------------------------------------------

    [Theory]
    [InlineData("совет", 1)]
    [InlineData("", 1)] // the model did not name the phrase
    [InlineData("Дай совет другу", 0)]
    public Task InsightFix_MoreVariants_AreOnlyForThePhraseOnScreen(string answeredPhrase, int expectedCount)
    {
        var stub = new InsightFixProvider { Translation = "Дай совет другу сегодня" };
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "подсказку");
            vm.Insights = [insight];
            stub.InsightResults.Enqueue([NewInsight("advice", answeredPhrase, "Дай рекомендацию другу")]);
            Assert.Equal(expectedCount, await vm.MoreInsightVariantsAsync(insight));
            Assert.Equal(1 + expectedCount, insight.Alternatives.Count);
        });
    }

    [Fact]
    public Task InsightFix_MoreVariantsForAMissingWord_AreStillAdded()
    {
        var stub = new InsightFixProvider { Translation = "Дай рекомендацию другу" };
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "подсказку");
            vm.Insights = [insight];
            Assert.True(insight.IsMissing);
            stub.InsightResults.Enqueue([NewInsight("advice", "рекомендацию", "наставление")]);
            Assert.Equal(1, await vm.MoreInsightVariantsAsync(insight));
        });
    }

    // ---- 9. history written by the previous version -----------------------

    [Fact]
    public Task InsightFix_InsightsSavedByOlderVersion_OpenWithoutPaidRequest()
    {
        var stub = new InsightFixProvider();
        return WithInsightMain(stub, async (vm, history) =>
        {
            var entry = history.Entries.First();
            entry.InsightsJson = "[{\"Word\":\"advice\",\"Current\":\"совет\",\"Kind\":\"Tone\",\"Alternatives\":[{\"Text\":\"рекомендация\",\"Explanation\":\"formal\"}]}]";
            vm.LoadFromQuickTranslate(entry.Source, entry.From, entry.To, entry);
            await vm.InsightsAsync();
            Assert.True(vm.InsightsVisible);
            Assert.Equal(0, stub.InsightsCalls);

            // a focused lookup saved by this version is still not a full scan
            entry.Insights = [NewInsight("advice", "совет", "рекомендация")];
            Assert.False(entry.Insights[0].FromFullScan);
        });
    }
}
