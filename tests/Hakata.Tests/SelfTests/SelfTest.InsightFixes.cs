using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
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
    sealed class InsightFixProvider : StubTranslationProvider
    {
        public string Translation = "Важный совет";
        public int InsightsCalls;
        public string? LastCurrentPhrase;
        public Queue<List<WordInsight>> InsightResults = new();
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
            return Task.FromResult(InsightResults.Count > 0 ? InsightResults.Dequeue() : new List<WordInsight>());
        }

        public override Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase,
            string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            LastCurrentPhrase = currentPhrase;
            return ApplyGate?.Task ?? Task.FromResult(existing.Replace(currentPhrase, chosenVariant));
        }
    }

    static WordInsight NewInsight(string word, string current, params string[] alternatives) => new()
    {
        Word = word,
        Current = current,
        Original = current,
        Alternatives = alternatives.Select(a => new Alternative { Text = a }).ToList(),
    };

    static AppSettings InsightFixSettings(InsightApplyMode mode) => new()
    {
        PersistenceDisabled = true,
        SaveExtras = true,
        SourceLang = "en",
        TargetLang = "ru",
        InsightsApplyMode = mode,
        Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
    };

    static Task WithInsightMain(InsightFixProvider stub, Func<TranslateViewModel, History, Task> body,
        InsightApplyMode mode = InsightApplyMode.InstantLocal) => WithTempHomeAsync(async home =>
    {
        var settings = InsightFixSettings(mode);
        var history = new History(home);
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        var speech = new InsightsTestProvider();
        using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator, speech, speech,
            new MicrophoneRecorder(), new FakePlayer());
        vm.InputText = "Important advice";
        await vm.TranslateAsync();
        Assert.Equal(stub.Translation, vm.OutputText);
        await body(vm, history);
    });

    static Task WithInsightQuick(InsightFixProvider stub, Func<QuickTranslateViewModel, Task> body,
        InsightApplyMode mode = InsightApplyMode.InstantLocal) => WithTempHomeAsync(async home =>
    {
        var settings = InsightFixSettings(mode);
        var history = new History(home);
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history);
        vm.SourceText = "Important advice";
        Assert.True(await vm.TranslateAsync());
        await body(vm);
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
                var insight = NewInsight("advice", "совет", "рекомендация");
                vm.Insights = [insight];
                host.UpdateLayout();
                var box = workspace.FindControl<TextBox>("OutputBox")!;
                Assert.False(box.IsReadOnly);

                var apply = vm.ApplyInsightVariantAsync(insight, "рекомендация");
                Assert.True(box.IsReadOnly);

                stub.ApplyGate!.SetResult("Важная рекомендация");
                Assert.True(await apply);
                Assert.Equal("Важная рекомендация", vm.OutputText);
                Assert.False(box.IsReadOnly);

                stub.ApplyGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var closed = vm.RevertInsightWordAsync(insight);
                Assert.True(box.IsReadOnly);
                vm.CloseInsightsCommand.Execute(null);
                Assert.False(box.IsReadOnly);
                stub.ApplyGate.SetResult("поздний ответ");
                Assert.False(await closed);
                Assert.Equal("Важная рекомендация", vm.OutputText);
            }
            finally { host.Close(); }
        }, InsightApplyMode.SmartAi);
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
            await vm.RevertInsightWordAsync(insight, useAiOverride: false);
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
            await vm.RevertInsightWordAsync(insight, useAiOverride: false);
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
            await vm.RevertInsightWordAsync(insight, useAiOverride: false);
            Assert.Equal("Важный совет, не рекомендация", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_IdenticalWords_AreNotGuessed() =>
        WithInsightMain(new InsightFixProvider { Translation = "совет друга, совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            TypeInto(vm, "сове друга, совет врача", "совет друга, совет врача");
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            Assert.Equal("совет друга, совет врача", vm.OutputText);

            // the user points at the word instead
            var second = vm.OutputText.LastIndexOf("совет", StringComparison.Ordinal);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false,
                selectionStart: second, selectionEnd: second + "совет".Length));
            Assert.Equal("совет друга, рекомендация врача", vm.OutputText);
            Assert.True(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
            Assert.Equal("совет друга, совет врача", vm.OutputText);
        });

    /// <summary>Reverts the word at <paramref name="start"/>, which the user has to click: it has identical ones.</summary>
    static async Task RevertByClick(TranslateViewModel vm, WordInsight insight, int start)
    {
        var text = vm.OutputText;
        Assert.False(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
        Assert.Equal(text, vm.OutputText);
        Assert.Contains(start, vm.InsightPick!.Places);
        Assert.True(vm.PickInsightPlace(start) >= 0);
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, variant, useAiOverride: false));
            vm.OutputText = afterDelete;
            Assert.Equal(current, insight.Current);
            Assert.False(insight.CanRevertWord);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, variant, useAiOverride: false));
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "подсказка", useAiOverride: false));
            Assert.Equal("советы друга, подсказка врача. Это рекомендация", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_InflectedByHand_VariantLeavesOtherWordsAlone() =>
        WithInsightMain(new InsightFixProvider { Translation = "Важный совет, а не рекомендация" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
            vm.Insights = [insight];
            TypeAt(vm, "Важный совет".Length, "ы");
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "подсказка", useAiOverride: false));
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
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            Assert.Null(vm.InsightPick);
            Assert.Equal(Loc.T("VM_Translate_InsightWordMissing"), vm.Status);
            TypeAt(vm, "Важный ".Length, "совет");
            Assert.False(insight.IsMissing);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            Assert.Equal("Важный рекомендация врача", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_RetypingADroppedWord_RestoresTheOriginal() =>
        WithInsightMain(new InsightFixProvider { Translation = "Это очень важный совет" }, async (vm, _) =>
        {
            var insight = NewInsight("very important", "очень важный", "важный");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "важный", useAiOverride: false));
            Assert.Equal("Это важный совет", vm.OutputText);
            TypeAt(vm, "Это ".Length, "очень ");
            Assert.False(insight.CanRevertWord);
            Assert.False(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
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
            Assert.Equal("valuable", vm.Insights[0].Word);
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
                await workspace.ApplyVariantFromControlAsync(new Button { DataContext = insight.Alternatives[1] }, fromPopover: false);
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            Assert.True(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
            Assert.Equal("рекомендация друга и совет врача", vm.OutputText);
        });

    [Fact]
    public Task InsightFix_Main_RevertAfterAiApply_AsksWhichOfIdenticalWords()
    {
        var stub = new InsightFixProvider { Translation = "рекомендация друга и важный совет врача", ApplyGate = new() };
        stub.ApplyGate.SetResult("рекомендация друга и важная рекомендация врача");
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            await RevertByClick(vm, insight, "рекомендация друга и важная ".Length);
            Assert.Equal("рекомендация друга и важная совет врача", vm.OutputText);
        }, InsightApplyMode.SmartAi);
    }

    [Fact]
    public Task InsightFix_Main_AfterOtherChanges_RevertAsksWhichWord() =>
        WithInsightMain(new InsightFixProvider { Translation = "мнение друга и совет врача" }, async (vm, _) =>
        {
            var opinion = NewInsight("opinion", "мнение", "рекомендация");
            var advice = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [opinion, advice];
            Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация", useAiOverride: false));
            Assert.True(await vm.ApplyInsightVariantAsync(opinion, "рекомендация", useAiOverride: false));
            vm.OutputText = "Одна рекомендация: " + vm.OutputText; // typed by hand
            Assert.Equal("Одна рекомендация: рекомендация друга и рекомендация врача", vm.OutputText);

            await RevertByClick(vm, advice, vm.OutputText.LastIndexOf("рекомендация", StringComparison.Ordinal));
            Assert.Equal("Одна рекомендация: рекомендация друга и совет врача", vm.OutputText);
            await RevertByClick(vm, opinion, "Одна рекомендация: ".Length);
            Assert.Equal("Одна рекомендация: мнение друга и совет врача", vm.OutputText);
        });

    [Theory]
    [InlineData("совет друга и совет отца", "совет и совет отца", InsightApplyMode.InstantLocal)]
    [InlineData("совет отца и совет друга помогли", "совет отца и совет помогли", InsightApplyMode.InstantLocal)]
    [InlineData("совет друга и совет отца", "совет и совет отца", InsightApplyMode.SmartAi)]
    [InlineData("совет отца и совет друга помогли", "совет отца и совет помогли", InsightApplyMode.SmartAi)]
    public Task InsightFix_Revert_AfterVariantThatIsTheStartOfThePhrase(string text, string applied, InsightApplyMode mode) =>
        WithInsightMain(new InsightFixProvider { Translation = text }, async (vm, _) =>
        {
            var insight = NewInsight("friend's advice", "совет друга", "совет");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "совет"));
            Assert.Equal(applied, vm.OutputText);
            if (mode == InsightApplyMode.SmartAi) await RevertByClick(vm, insight, text.IndexOf("совет друга", StringComparison.Ordinal));
            else Assert.True(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
            Assert.Equal(text, vm.OutputText);
        }, mode);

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
                Assert.True(await vm.ApplyInsightVariantAsync(opinion, "рекомендация", useAiOverride: false));
                Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация", useAiOverride: false));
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            await vm.InsightsForPhraseAsync("рекомендация", fromOutput: true, outputStart: "рекомендация друга и ".Length);
            Assert.Equal(0, stub.InsightsCalls);
            await vm.InsightsForPhraseAsync("рекомендация", fromOutput: true, outputStart: 0);
            Assert.Equal(1, stub.InsightsCalls); // a new lookup, not the other word
        });
    }

    [Theory]
    [InlineData("Рекомендация друга лучше совета врача", "совета", "Рекомендация друга лучше рекомендации врача", "Рекомендация друга лучше совета врача")]
    [InlineData("Без совета врача рекомендация друга бесполезна", "совета", "Без рекомендации врача рекомендация друга бесполезна", "Без совета врача рекомендация друга бесполезна")]
    [InlineData("Этот, как рекомендация отца, совет врача важен", "совет", "Эта, как рекомендация отца, рекомендация врача важна", "Эта, как рекомендация отца, совет врача важна")]
    [InlineData("совет врача и рекомендация отца важны\n", "совет", "рекомендация врача и рекомендация отца важны", "совет врача и рекомендация отца важны")]
    public Task InsightFix_RevertAfterAiRewrite_FindsTheRewrittenWord(string text, string current, string answer, string reverted)
    {
        var stub = new InsightFixProvider { Translation = text, ApplyGate = new() };
        stub.ApplyGate.SetResult(answer);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", current, "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            var hasIdentical = InsightTracker.FindPlaces(vm.OutputText, insight).Count > 1;
            if (hasIdentical) await RevertByClick(vm, insight, reverted.IndexOf(current, StringComparison.Ordinal));
            else Assert.True(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
            Assert.Equal(reverted, vm.OutputText);
        }, InsightApplyMode.SmartAi);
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
            Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация", useAiOverride: false));
            Assert.True(await vm.ApplyInsightVariantAsync(view, "позиция"));
            await RevertByClick(vm, advice, vm.OutputText.LastIndexOf("рекомендация", StringComparison.Ordinal));
            Assert.Equal("моя позиция важна: рекомендация отца и совет врача хорошие", vm.OutputText);
        }, InsightApplyMode.SmartAi);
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
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "подсказка", useAiOverride: false));
            Assert.Equal(afterDelete, vm.OutputText);
        });

    [Theory]
    [InlineData("рекомендация друга и врача")] // the word and its space
    [InlineData("")] // the whole text
    public Task InsightFix_DeleteAndUndo_RevertAsksWhichWord(string afterDelete) =>
        WithInsightMain(new InsightFixProvider { Translation = "рекомендация друга и совет врача" }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            TypeInto(vm, afterDelete, vm.OutputText);
            await RevertByClick(vm, insight, "рекомендация друга и ".Length);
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
            Assert.True(await vm.ApplyInsightVariantAsync(edited, "совет", useAiOverride: false));

            var second = "совет друга и ".Length;
            var lookedUp = await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false, outputStart: second);
            Assert.False(lookedUp!.CanRevertWord);
            Assert.Same(edited, await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false, outputStart: 0));

            Assert.True(await vm.ApplyInsightVariantAsync(lookedUp, "подсказка", useAiOverride: false));
            Assert.Equal("совет друга и подсказка врача", vm.OutputText);
            Assert.True(await vm.RevertInsightWordAsync(edited, useAiOverride: false) || vm.PickInsightPlace(0) >= 0);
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
            Assert.True(await vm.ApplyInsightVariantAsync(vm.Insights[0], "подсказка", useAiOverride: false));
            Assert.Equal("совет друга и подсказка врача", vm.OutputText);
        });
    }

    [Fact]
    public Task InsightFix_EditedInsight_IgnoresTheSameWordSelectedElsewhere() =>
        WithInsightQuick(new InsightFixProvider { Translation = "рекомендация друга и совет врача" }, async vm =>
        {
            var insight = NewInsight("advice", "совет", "рекомендация", "подсказка");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "подсказка", useAiOverride: false,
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAiOverride: false));
            vm.OutputText = afterDelete;
            vm.Insights = [insight]; // a reload of the list must not make it certain either
            Assert.False(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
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
            Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация"));
            Assert.True(important.IsMissing);
            stub.ApplyGate = new();
            stub.ApplyGate.SetResult("Важный совет");
            Assert.True(await vm.RevertInsightWordAsync(advice));
            Assert.False(important.IsMissing);
            Assert.True(await vm.ApplyInsightVariantAsync(important, "ценный", useAiOverride: false));
            Assert.Equal("Ценный совет", vm.OutputText);
        }, InsightApplyMode.SmartAi);
    }

    [Fact]
    public Task InsightFix_AiReplacesTheWordTwice_RevertAsksWhich()
    {
        var stub = new InsightFixProvider { Translation = "Совет врача. Совет важен", ApplyGate = new() };
        stub.ApplyGate.SetResult("Рекомендация врача. Рекомендация важна");
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "Совет", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            await RevertByClick(vm, insight, 0);
            Assert.Equal("Совет врача. Рекомендация важна", vm.OutputText);
        }, InsightApplyMode.SmartAi);
    }

    [Fact]
    public Task InsightFix_RevertAfterAiAgreement_KeepsTheAdjective()
    {
        var stub = new InsightFixProvider { Translation = "Это важное мнение врача", ApplyGate = new() };
        stub.ApplyGate.SetResult("Это о важной рекомендации врача");
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("opinion", "мнение", "рекомендация");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.Equal("рекомендации", insight.Current);
            Assert.True(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
            Assert.Equal("Это о важной мнение врача", vm.OutputText);
        }, InsightApplyMode.SmartAi);
    }

    [Theory]
    [InlineData("Это важное мнение врача", "Это о важной рекомендации врача", "рекомендация", "рекомендации")]
    [InlineData("Это важное мнение врача", "Это о важной ценной рекомендации врача", "ценная рекомендация", "ценной рекомендации")]
    [InlineData("Это важное мнение врача", "Это о ценной рекомендации врача", "ценная рекомендация", "ценной рекомендации")] // "важное" is replaced
    [InlineData("Он сделал важный шаг", "Он пошёл на важный риск", "идти", "идти")] // not recognised: nobody else's words
    public void InsightFix_AiAppliedPhrase_HasNoForeignWords(string before, string after, string variant, string expected) =>
        Assert.Equal(expected, InsightMatcher.ExtractSmartAppliedPhrase(before, after, variant));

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
            Assert.False(await vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            Assert.False(vm.IsExtraBusy);
            Assert.NotNull(vm.InsightPick); // still waits for the click after the request is over
            Assert.True(vm.PickInsightPlace(second) >= 0);
            Assert.Equal("совет друга, рекомендация врача", vm.OutputText);
        }, InsightApplyMode.SmartAi);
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

    static Button VariantChip(Window host) =>
        host.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("quickVariantChip") && b.IsEffectivelyVisible);

    static Button RestoreButton(Window host) => host.GetVisualDescendants().OfType<IconButton>()
        .First(b => b.Icon == Material.Icons.MaterialIconKind.Restore && b.IsEffectivelyVisible);

    static Task WithInsightWindow(bool isQuick, string translation, WordInsight insight, Action<Window, TextBox, Func<InsightPick?>, Func<string>> body,
        InsightApplyMode mode = InsightApplyMode.InstantLocal)
    {
        var stub = new InsightFixProvider { Translation = translation };
        if (!isQuick)
            return WithInsightMain(stub, (vm, _) =>
            {
                var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
                var host = new Window { Width = 1000, Height = 900, Content = workspace };
                host.Show();
                try
                {
                    vm.Insights = [insight];
                    vm.InsightsVisible = true;
                    Settle(host);
                    body(host, workspace.FindControl<TextBox>("OutputBox")!, () => vm.InsightPick, () => vm.OutputText);
                }
                finally { host.Close(); }
                return Task.CompletedTask;
            }, mode);
        return WithInsightQuick(stub, vm =>
        {
            var host = new Views.QuickTranslateWindow(vm) { Width = 700, Height = 800 };
            host.Show();
            try
            {
                vm.Insights = [insight];
                vm.InsightsVisible = true;
                Settle(host);
                body(host, host.FindControl<TextBox>("OutputBox")!, () => vm.InsightPick, () => vm.OutputText);
            }
            finally { host.Close(); }
            return Task.CompletedTask;
        }, mode);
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
                await workspace.ApplyVariantFromControlAsync(new Button { DataContext = insight.Alternatives[0] }, fromPopover: true);
                Settle(host);
                Assert.Equal("совет друга, совет врача", vm.OutputText);
                Assert.NotNull(vm.InsightPick);
                Assert.False(workspace.FindControl<Popup>("WordInsightPopup")!.IsOpen); // it would cover the words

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
                await workspace.ApplyVariantFromControlAsync(new Button { DataContext = insight.Alternatives[0] }, fromPopover: true);
                Assert.Equal("совет друга, рекомендация врача", vm.OutputText);
            }
            finally { host.Close(); }
        });

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightFix_MissingWord_DisablesButtonsOnlyInLocalMode(bool isQuick) =>
        WithInsightWindow(isQuick, "Важный совет врача", NewInsight("advice", "совет", "рекомендация"), (host, box, _, _) =>
        {
            Assert.True(VariantChip(host).IsEffectivelyEnabled);
            box.Text = "Важный врача";
            Settle(host);
            Assert.False(VariantChip(host).IsEffectivelyEnabled);
            switch (box.DataContext)
            {
                case TranslateViewModel vm: vm.UseSmartInsightApply = true; break;
                case QuickTranslateViewModel vm: vm.UseSmartInsightApply = true; break;
            }
            Settle(host);
            Assert.True(VariantChip(host).IsEffectivelyEnabled);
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

    static Button VariantChip(Window host, Alternative variant) =>
        host.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.DataContext, variant) && b.IsEffectivelyVisible);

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
                var popup = workspace.FindControl<Popup>("WordInsightPopup")!;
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
                await workspace.ApplyVariantFromControlAsync(new Button { DataContext = insight.Alternatives[0] }, fromPopover: true);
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
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендации", useAiOverride: false));
            Assert.Equal("Нет рекомендации врача", vm.OutputText);
            Assert.True(await vm.RevertInsightWordAsync(insight, useAiOverride: false));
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
                    await Check(host, host.FindControl<TextBox>("OutputBox")!, () => vm.ApplyInsightVariantAsync(insight, "рекомендация"));
                }
                finally { host.Close(); }
            }, InsightApplyMode.SmartAi);
        return WithInsightMain(stub, async (vm, _) =>
        {
            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 1000, Height = 900, Content = workspace };
            host.Show();
            try
            {
                vm.Insights = [insight];
                await Check(host, workspace.FindControl<TextBox>("OutputBox")!, () => vm.ApplyInsightVariantAsync(insight, "рекомендация"));
            }
            finally { host.Close(); }
        }, InsightApplyMode.SmartAi);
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

    // ---- 8. history written by the previous version -----------------------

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
