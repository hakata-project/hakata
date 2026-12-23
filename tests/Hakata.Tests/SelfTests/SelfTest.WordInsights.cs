using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Settings;
using Xunit;

namespace Hakata;

public partial class SelfTest
{
    [Fact]
    public void WordInsights_Prompts_RespectOptionsLanguageContextFocusAndSteering()
    {
        Assert.Equal("Russian", Prompts.ResolveInsightExplanationLanguage(InsightExplanationLanguage.Ui, "en", "de", "ru"));
        Assert.Equal("Simplified Chinese", Prompts.ResolveInsightExplanationLanguage(InsightExplanationLanguage.Ui, "en", "de", "zh-CN"));
        Assert.Equal("Japanese", Prompts.ResolveInsightExplanationLanguage(InsightExplanationLanguage.Ui, "en", "de", "ja"));
        Assert.Equal("English", Prompts.ResolveInsightExplanationLanguage(InsightExplanationLanguage.English, "ru", "de", "ru"));
        Assert.Equal("German", Prompts.ResolveInsightExplanationLanguage(InsightExplanationLanguage.Target, "en", "de", "ru"));
        Assert.Equal("French", Prompts.ResolveInsightExplanationLanguage(InsightExplanationLanguage.Source, "fr", "de", "ru"));
        Assert.Contains("SOURCE", Prompts.ResolveInsightExplanationLanguage(InsightExplanationLanguage.Source, "auto", "de", "ru"));

        var styleCtx = Prompts.FormatInsightStyleContext(new TranslationOptions
        {
            Formality = Formality.Formal,
            Style = Style.Literal,
            Context = "B2B SaaS contract",
        });
        Assert.NotNull(styleCtx);
        Assert.Contains("Formality: formal", styleCtx);
        Assert.Contains("Style: literal", styleCtx);
        Assert.Contains("B2B SaaS contract", styleCtx);
        Assert.Null(Prompts.FormatInsightStyleContext(new TranslationOptions()));

        var general = Prompts.InsightsSystem("en", "ru", new InsightRequestOptions(
            MaxWords: 6,
            VariantsPerWord: 4,
            ExplanationLanguage: "Russian",
            StyleContext: styleCtx), "f-gen");
        Assert.Contains("Pick up to 6", general);
        Assert.Contains("give 4 distinct Russian variants", general);
        Assert.Contains("ALL in plain Russian", general);
        Assert.Contains("Inflect each variant", general);
        Assert.Contains("B2B SaaS contract", general);
        Assert.Contains("<f-gen>", general);

        var focused = Prompts.InsightsSystem("en", "ru", new InsightRequestOptions(
            VariantsPerWord: 3,
            ExplanationLanguage: "Russian",
            FocusPhrase: "важный совет",
            FocusIsFromOutput: true,
            ExcludeVariants: ["ценный совет"],
            Steering: InsightSteering.Formal), "f-foc");
        Assert.Contains("FOCUS PHRASE from EXISTING TRANSLATION", focused);
        Assert.Contains("ONE whole unit", focused);
        Assert.Contains("NEVER narrow, split, or cherry-pick a single word", focused);
        Assert.Contains("exactly 1 insight", focused);
        Assert.Contains("more formal", focused);
        Assert.Contains("EXCLUDE VARIANTS", focused);

        var focusedSource = Prompts.InsightsSystem("en", "ru", new InsightRequestOptions(
            VariantsPerWord: 3,
            ExplanationLanguage: "Russian",
            FocusPhrase: "Anthropic have dropped their own coding language",
            FocusIsFromOutput: false), "f-src");
        Assert.Contains("FOCUS PHRASE from SOURCE", focusedSource);
        Assert.Contains("ONE whole unit", focusedSource);
        Assert.Contains("NEVER narrow, split, or cherry-pick a single word", focusedSource);
        Assert.Contains("Copy FOCUS PHRASE verbatim into \"word\"", focusedSource);

        var quoted = Prompts.InsightsUserText("a \"soft launch\"", "\"мягкий запуск\"", "\"мягкий запуск\"", focusIsFromOutput: true, ["\"тихий старт\""]);
        Assert.Contains("FOCUS PHRASE (from EXISTING TRANSLATION):\n\"мягкий запуск\"", quoted);
        Assert.Contains("EXCLUDE VARIANTS:\n\"тихий старт\"", quoted);

        var userText = Prompts.InsightsUserText("important advice", "важный совет", "важный совет", focusIsFromOutput: true, ["ценный совет"]);
        Assert.Contains("FOCUS PHRASE (from EXISTING TRANSLATION):\nважный совет", userText);
        Assert.Contains("EXCLUDE VARIANTS:\nценный совет", userText);

        // "wrench" and "key" may both be "ключ" in the translation
        var sameTranslation = Prompts.InsightsUserText("a wrench and a key", "ключ и ключ", "ключ", focusIsFromOutput: true, focusSourceWord: "key");
        Assert.Contains("FOCUS PHRASE TRANSLATES (from SOURCE):\nkey", sameTranslation);
    }

    [Fact]
    public async Task WordInsights_Provider_FocusPhrase_PrefersFullPhraseOverSubWord()
    {
        var handler = new DelegateHttpHandler(_ =>
        {
            var payload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = JsonSerializer.Serialize(new
                            {
                                insights = new[]
                                {
                                    new
                                    {
                                        word = "dropped",
                                        current = "выпустили",
                                        kind = "Tone",
                                        note = "Slangy verb",
                                        alternatives = new[] { new { text = "выкатили", explanation = "slang" } },
                                    },
                                    new
                                    {
                                        word = "Anthropic have dropped their own coding language",
                                        current = "Anthropic выпустили собственный язык программирования",
                                        kind = "Tone",
                                        note = "Whole phrase tone",
                                        alternatives = new[]
                                        {
                                            new { text = "Anthropic выкатили собственный язык программирования", explanation = "casual tech tone" },
                                        },
                                    },
                                },
                            }),
                        },
                    },
                },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        });

        using var http = new HttpClient(handler);
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
        };
        var provider = new OpenAiCompatibleProvider(http, settings);
        var opts = new InsightRequestOptions(
            VariantsPerWord: 3,
            ExplanationLanguage: "English",
            FocusPhrase: "Anthropic have dropped their own coding language",
            FocusIsFromOutput: false);

        var items = await provider.InsightsWithOptionsAsync(
            "Anthropic have dropped their own coding language on GitHub",
            "Anthropic выпустили собственный язык программирования на GitHub",
            "en", "ru", opts, null, TestContext.Current.CancellationToken);

        var picked = Assert.Single(items);
        Assert.Equal("Anthropic have dropped their own coding language", picked.Word);
        Assert.Equal("Anthropic выкатили собственный язык программирования", picked.Alternatives[0].Text);
    }

    [Fact]
    public async Task WordInsights_Provider_ParsesNoteOriginalAndDeduplicatesVariants()
    {
        string? capturedBody = null;
        var handler = new DelegateHttpHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            var payload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = JsonSerializer.Serialize(new
                            {
                                insights = new[]
                                {
                                    new
                                    {
                                        word = "advice",
                                        current = "совет",
                                        kind = "Тон",
                                        note = "Зависит от степени официальности",
                                        alternatives = new[]
                                        {
                                            new { text = "совет", explanation = "duplicate of current" },
                                            new { text = "рекомендация", explanation = "более официально" },
                                            new { text = "рекомендация", explanation = "case duplicate" },
                                            new { text = "подсказка", explanation = "excluded item" },
                                            new { text = "наставление", explanation = "более весомо" },
                                        },
                                    },
                                },
                            }),
                        },
                    },
                },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
        };
        var provider = new OpenAiCompatibleProvider(http, settings);
        var opts = new InsightRequestOptions(
            MaxWords: 2,
            VariantsPerWord: 3,
            ExplanationLanguage: "Russian",
            FocusPhrase: "advice",
            ExcludeVariants: ["подсказка"],
            Steering: InsightSteering.Formal);

        var items = await provider.InsightsWithOptionsAsync("Good advice", "Хороший совет", "en", "ru", opts, routeOverride: null, CancellationToken.None);

        Assert.NotNull(capturedBody);
        Assert.Contains("more formal", capturedBody);
        Assert.Contains("in plain Russian", capturedBody);
        Assert.Single(items);
        var item = items[0];
        Assert.Equal("advice", item.Word);
        Assert.Equal("совет", item.Current);
        Assert.Equal("совет", item.Original);
        Assert.Equal("Зависит от степени официальности", item.Note);
        Assert.Equal(["рекомендация", "наставление"], item.Alternatives.Select(a => a.Text).ToArray());
    }

    [Fact]
    public void WordInsights_InsightMatcher_SpanLookupAndCapitalizationPreservation()
    {
        var insight = new WordInsight
        {
            Word = "important",
            Current = "важный",
            Original = "значимый",
            Alternatives = [new Alternative { Text = "ценный" }],
        };

        Assert.True(InsightMatcher.TryFindSpan("Это важный шаг.", insight, out var outStart, out var outLen));
        Assert.Equal("важный", "Это важный шаг.".Substring(outStart, outLen));

        Assert.True(InsightMatcher.TryFindSourceSpan("This is an important step.", insight, out var srcStart, out var srcLen));
        Assert.Equal("important", "This is an important step.".Substring(srcStart, srcLen));

        // Case-insensitive sentence-start replacement preserves leading capital
        var capInsight = new WordInsight { Current = "hello", Alternatives = [new Alternative { Text = "greetings" }] };
        Assert.True(InsightMatcher.TryApplyVariant("Hello world", capInsight, "greetings", 0, 0, out var capResult));
        Assert.Equal("Greetings world", capResult.UpdatedText);

        // Mixed-case tokens like "iPhone" keep their intentional casing
        var brandInsight = new WordInsight { Current = "phone", Alternatives = [new Alternative { Text = "iPhone" }] };
        Assert.True(InsightMatcher.TryApplyVariant("Phone call", brandInsight, "iPhone", 0, 0, out var brandResult));
        Assert.Equal("iPhone call", brandResult.UpdatedText);
    }

    [Fact]
    public void WordInsights_SettingsNormalizerAndViewModel_RoundTripAndClamping()
    {
        var s = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            AutoInsights = true,
            AutoInsightsMaxChars = -50,
            InsightsMaxWords = 99,
            InsightsVariantsPerWord = 1,
            InsightsExplanationLanguage = (InsightExplanationLanguage)42,
            InsightsApplyMode = (InsightApplyMode)77,
        };
        SettingsNormalizer.Normalize(s);
        Assert.Equal(0, s.AutoInsightsMaxChars);
        Assert.Equal(AppSettings.MaxInsightsMaxWords, s.InsightsMaxWords);
        Assert.Equal(AppSettings.MinInsightsVariantsPerWord, s.InsightsVariantsPerWord);
        Assert.Equal(InsightExplanationLanguage.Ui, s.InsightsExplanationLanguage);
        Assert.Equal(InsightApplyMode.SmartAi, s.InsightsApplyMode);
        Assert.False(s.WantsAutoInsights("short"));

        s.AutoInsightsMaxChars = 20;
        Assert.True(s.WantsAutoInsights("short text"));
        Assert.False(s.WantsAutoInsights(new string('x', 25)));

        s.PersistenceDisabled = true;
        var svc = new SettingsService(s);
        using var vm = new SettingsViewModel(svc);
        Assert.False(vm.IsDirty);

        vm.AutoInsights = false;
        Assert.True(vm.IsDirty);
        vm.AutoInsights = true;
        Assert.False(vm.IsDirty);

        vm.AutoInsightsMaxChars = 500;
        vm.InsightsMaxWords = 5;
        vm.InsightsVariantsPerWord = 4;
        vm.SelectedInsightExplanationLanguage = SettingsViewModel.InsightExplanationLanguageChoices.First(c => c.Value == InsightExplanationLanguage.Target);
        vm.SelectInstantLocalInsightApplyCommand.Execute(null);
        Assert.True(vm.IsDirty);
        Assert.True(vm.IsInstantLocalInsightApply);

        vm.SaveCommand.Execute(null);
        Assert.False(vm.IsDirty);
        Assert.Equal(500, s.AutoInsightsMaxChars);
        Assert.Equal(5, s.InsightsMaxWords);
        Assert.Equal(4, s.InsightsVariantsPerWord);
        Assert.Equal(InsightExplanationLanguage.Target, s.InsightsExplanationLanguage);
        Assert.Equal(InsightApplyMode.InstantLocal, s.InsightsApplyMode);
    }

    [AvaloniaFact]
    public void WordInsights_SettingsSearchIndex_FindsNewWordInsightsSection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-ss-test-" + Guid.NewGuid().ToString("n"));
        var s = new AppSettings { PersistenceDisabled = true };
        var svc = new SettingsService(s);
        using var vm = new SettingsViewModel(svc);
        var window = new SettingsWindow(vm, new History(dir));
        try
        {
            var entries = SettingsSearchIndex.Build(window.FindControl<TabControl>("Tabs")!);
            var hits = SettingsSearchIndex.Search(entries, "Auto-load word insights");
            Assert.Contains(hits, e => e.Title.Contains("Auto-load word insights", StringComparison.OrdinalIgnoreCase));
            var langHits = SettingsSearchIndex.Search(entries, "Explanation language");
            Assert.Contains(langHits, e => e.Title.Contains("Explanation language", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            window.Close();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_TranslateViewModel_FocusMergeSteeringRevertGlossaryAndAutoLoad()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-wi-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                AutoInsights = true,
                AutoInsightsMaxChars = 100,
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            // 1. Auto-load triggers on short translation quietly (inline underlines + toolbar dot, card stays closed)
            vm.InputText = "Important advice";
            await vm.TranslateAsync();
            await coordinator.UntilIdleAsync();
            Assert.Equal(1, stub.InsightsCalls);
            Assert.False(vm.InsightsVisible);
            Assert.True(vm.HasCachedInsightsIndicator);
            Assert.Contains("1", vm.InsightsTip);
            Assert.Single(vm.Insights);
            Assert.Equal("advice", vm.Insights[0].Word);

            // Clicking Key nuances explicitly opens the cached card at 0 extra requests
            await vm.InsightsAsync();
            Assert.True(vm.InsightsVisible);
            Assert.Equal(1, stub.InsightsCalls);

            // 2. Cached phrase lookup returns immediately with 0 extra API calls
            var cached = await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false);
            Assert.NotNull(cached);
            Assert.Equal(1, stub.InsightsCalls);
            Assert.Same(vm.Insights[0], cached);

            // 3. Focused phrase for a different word prepends without clearing existing insights
            var focused = await vm.InsightsForPhraseAsync("Important", fromOutput: false, openCard: false);
            Assert.NotNull(focused);
            Assert.Equal(2, stub.InsightsCalls);
            Assert.Equal(2, vm.Insights.Count);
            Assert.Equal("Important", vm.Insights[0].Word);
            Assert.Equal("advice", vm.Insights[1].Word);

            // 4. More variants with steering appends distinct items and passes ExcludeVariants
            var added = await vm.MoreInsightVariantsAsync(vm.Insights[0], InsightSteering.Formal);
            Assert.Equal(1, added);
            Assert.Equal(InsightSteering.Formal, stub.LastOptions?.Steering);
            Assert.Equal("Важный", stub.LastOptions?.FocusPhrase);
            Assert.True(stub.LastOptions?.FocusIsFromOutput);
            Assert.Equal("Important", stub.LastOptions?.FocusSourceWord);
            Assert.Contains("ценный", stub.LastOptions?.ExcludeVariants ?? []);
            Assert.Contains(vm.Insights[0].Alternatives, a => a.Text == "значимый");

            // 5. Instant local apply updates output, Current, Original, and IsActive without calling ApplyInsightAsync
            var appliedLocal = await vm.ApplyInsightVariantAsync(vm.Insights[0], "ценный");
            Assert.True(appliedLocal);
            Assert.Equal(0, stub.ApplyCalls);
            Assert.Equal("Ценный совет", vm.OutputText);
            Assert.Equal("Ценный", vm.Insights[0].Current);
            Assert.Equal("Важный", vm.Insights[0].Original);
            Assert.True(vm.Insights[0].CanRevertWord);
            Assert.True(vm.Insights[0].Alternatives.First(a => a.Text == "ценный").IsActive);

            // 6. Per-click Shift override forces Smart AI even when default mode is InstantLocal
            var appliedAi = await vm.ApplyInsightVariantAsync(vm.Insights[0], "значимый", useAiOverride: true);
            Assert.True(appliedAi);
            Assert.Equal(1, stub.ApplyCalls);
            Assert.Equal("Значимый совет", vm.OutputText);

            // 7. Single-word revert restores Original
            var reverted = await vm.RevertInsightWordAsync(vm.Insights[0], useAiOverride: false);
            Assert.True(reverted);
            Assert.Equal("Важный совет", vm.OutputText);
            Assert.False(vm.Insights[0].CanRevertWord);

            // 8. Glossary loop: TranslateAs + deduplication + DoNotTranslate
            var variant = vm.Insights[0].Alternatives.First(a => a.Text == "ценный");
            Assert.True(vm.SaveInsightToGlossary(vm.Insights[0], variant));
            Assert.True(vm.HasActiveGlossary);
            Assert.Single(settings.Options.Glossary);
            Assert.True(vm.Insights[0].IsInGlossary);
            Assert.True(variant.IsInGlossary);

            // Updating same term to DoNotTranslate replaces instead of duplicating
            Assert.True(vm.SaveInsightDoNotTranslate(vm.Insights[0]));
            Assert.Single(settings.Options.Glossary);
            Assert.Equal(GlossaryRuleKind.DoNotTranslate, settings.Options.Glossary[0].Kind);
            Assert.True(vm.Insights[0].IsDoNotTranslate);

            // 9. Ctrl+I shortcut invokes KeyboardHost hook
            var hostCalled = false;
            vm.KeyboardHost = new FakeKeyboardHost(() => { hostCalled = true; return Task.FromResult(true); });
            Assert.True(vm.WillHandleShortcut(ShortcutKey.I, ctrl: true, shift: false));
            Assert.True(await vm.HandleShortcutAsync(ShortcutKey.I, ctrl: true, shift: false));
            Assert.True(hostCalled);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_QuickTranslateViewModel_OnDemandApplyAndShortcut()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-qwi-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var qvm = new QuickTranslateViewModel(svc, coordinator, history);

            qvm.SourceText = "Important advice";
            Assert.True(await qvm.TranslateAsync());
            Assert.Equal("Важный совет", qvm.OutputText);
            Assert.False(qvm.InsightsVisible); // Quick Translate stays on-demand

            // Ctrl+I triggers on-demand insights
            Assert.True(qvm.WillHandleShortcut(ShortcutKey.I, ctrl: true, shift: false));
            Assert.True(await qvm.HandleShortcutAsync(ShortcutKey.I, ctrl: true, shift: false));
            Assert.True(qvm.InsightsVisible);
            Assert.Single(qvm.Insights);

            // Applying a variant locally updates OutputText and history
            Assert.True(await qvm.ApplyInsightVariantAsync(qvm.Insights[0], "рекомендация"));
            Assert.Equal("Важный рекомендация", qvm.OutputText);
            Assert.Equal("Важный рекомендация", history.Entries[0].Output);

            // Focused word lookup prepends cleanly
            await qvm.InsightsForPhraseAsync("Important", fromOutput: false);
            Assert.Equal(2, qvm.Insights.Count);
            Assert.Equal("Important", qvm.Insights[0].Word);

            // Clearing source clears insights
            qvm.ClearSourceCommand.Execute(null);
            Assert.False(qvm.InsightsVisible);
            Assert.Empty(qvm.Insights);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public async Task WordInsights_Workspace_FloatingSelectionPillAppearsUnderSelectedWord()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-pill-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                host.UpdateLayout();

                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                var pill = workspace.FindControl<Button>("OutputSelectionNuancePill")!;
                var pillLabel = workspace.FindControl<TextBlock>("OutputSelectionNuanceLabel")!;
                Assert.False(pill.IsVisible);

                // Select "совет" in "Важный совет"
                var start = outputBox.Text!.IndexOf("совет", StringComparison.Ordinal);
                outputBox.Focus();
                outputBox.SelectionStart = start;
                outputBox.SelectionEnd = start + "совет".Length;
                host.UpdateLayout();

                Assert.True(pill.IsVisible);
                Assert.Equal("Variants", pillLabel.Text);
                Assert.True(Canvas.GetTop(pill) > 0);
                Assert.True(Canvas.GetLeft(pill) >= 6);

                // Opening the popover must anchor in window coordinates inside the right (Translation) pane
                Assert.True(await workspace.TriggerInsightsShortcutAsync());
                host.UpdateLayout();
                var popup = workspace.FindControl<Avalonia.Controls.Primitives.Popup>("WordInsightPopup")!;
                Assert.True(popup.IsOpen);
                Assert.False(popup.IsLightDismissEnabled);
                Assert.Same(workspace, popup.PlacementTarget);
                Assert.True(workspace.LastPopoverAnchorRect.HasValue, "Expected Avalonia to invoke CustomPopupPlacementCallback");
                var anchorRect = workspace.LastPopoverAnchorRect!.Value;
                Assert.True(anchorRect.X > 400, $"Expected popover X in right pane (>400), got {anchorRect.X}");
                Assert.True(anchorRect.Y > 20, $"Expected popover Y below pane header (>20), got {anchorRect.Y}");
                var popoverRoot = workspace.FindControl<StackPanel>("WordInsightPopoverRoot")!;
                Assert.Equal("Arrow", popoverRoot.Cursor?.ToString());
                foreach (var tb in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popoverRoot).OfType<TextBlock>())
                {
                    if (tb.Classes.Contains("link")) continue;
                    Assert.NotEqual("Ibeam", tb.Cursor?.ToString());
                }
                Assert.True(workspace.TryCloseWordInsightPopover());
                Assert.False(popup.IsOpen);

                // While PopoverBusy is true, footer progress bar stays hidden so only the popover bar animates
                vm.IsExtraBusy = true;
                vm.PopoverBusy = true;
                Assert.True(vm.ShowProgress);
                Assert.False(vm.ShowFooterProgress);
                vm.PopoverBusy = false;
                Assert.True(vm.ShowFooterProgress);
                vm.IsExtraBusy = false;
                Assert.False(vm.ShowFooterProgress);

                // Clearing selection hides the floating pill
                outputBox.SelectionEnd = start;
                Assert.False(pill.IsVisible);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public void WordInsights_IndeterminateBar_StartsStopsAndDetachesCleanly()
    {
        var bar = new Controls.IndeterminateBar { Height = 2, IsRunning = true };
        // Must not start timer before being attached to a visual tree
        Assert.False(bar.IsTimerRunning);

        var host = new Window { Width = 300, Height = 100, Content = bar };
        host.Show();
        try
        {
            host.UpdateLayout();
            Assert.True(bar.IsTimerRunning);

            bar.IsRunning = false;
            Assert.False(bar.IsTimerRunning);

            bar.IsRunning = true;
            Assert.True(bar.IsTimerRunning);

            // Resizing to zero width and back must never throw or stop animation
            bar.Width = 0;
            host.UpdateLayout();
            bar.Width = 240;
            host.UpdateLayout();
            Assert.True(bar.IsTimerRunning);

            // Detaching stops the timer immediately
            host.Content = null;
            host.UpdateLayout();
            Assert.False(bar.IsTimerRunning);
        }
        finally
        {
            host.Close();
        }
    }

    [Fact]
    public async Task WordInsights_PopoverCancel_CardMoreFooterProgress_AndOpenGuard()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-audit-vm-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                AutoInsights = false,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            vm.InputText = "Important advice";
            await vm.TranslateAsync();

            // 1. Dismissing an in-flight popover cancels the request and re-enables toolbar actions
            var gate = new TaskCompletionSource<List<WordInsight>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.InsightsGate = ct =>
            {
                entered.TrySetResult();
                ct.Register(() => gate.TrySetCanceled(ct));
                return gate.Task;
            };

            var ct = TestContext.Current.CancellationToken;
            var pendingPopover = vm.InsightsForPhraseAsync("Important", fromOutput: false, openCard: false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.True(vm.PopoverBusy);
            Assert.True(vm.IsExtraBusy);
            Assert.False(vm.ShowFooterProgress);
            Assert.False(vm.CanOpenPopoverForPhrase("uncached", fromOutput: false));

            vm.CancelPopoverInsights();
            await pendingPopover.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.False(vm.PopoverBusy);
            Assert.False(vm.IsExtraBusy);
            Assert.True(vm.ExtrasEnabled);

            // 2. Card "+ More" keeps PopoverBusy=false and ShowFooterProgress=true even when PopoverInsight holds the same insight
            stub.InsightsGate = null;
            var loaded = await vm.InsightsForPhraseAsync("Important", fromOutput: false, openCard: true);
            Assert.NotNull(loaded);
            Assert.Same(loaded, vm.PopoverInsight);

            var moreGate = new TaskCompletionSource<List<WordInsight>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var moreEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.InsightsGate = ct =>
            {
                moreEntered.TrySetResult();
                ct.Register(() => moreGate.TrySetCanceled(ct));
                return moreGate.Task;
            };

            var pendingMore = vm.MoreInsightVariantsAsync(loaded, InsightSteering.Formal, fromPopover: false);
            await moreEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.True(vm.IsExtraBusy);
            Assert.False(vm.PopoverBusy);
            Assert.True(vm.ShowFooterProgress);
            // Cached phrase can still be opened immediately even while another extra is busy
            Assert.True(vm.CanOpenPopoverForPhrase("Important", fromOutput: false));
            Assert.False(vm.CanOpenPopoverForPhrase("other", fromOutput: false));

            moreGate.TrySetResult(
            [
                new WordInsight
                {
                    Word = "Important",
                    Current = "Важный",
                    Original = "Важный",
                    Alternatives = [new Alternative { Text = "значимый", Explanation = "более официально" }],
                },
            ]);
            var added = await pendingMore.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.Equal(1, added);
            Assert.False(vm.IsExtraBusy);
            Assert.False(vm.PopoverBusy);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public async Task WordInsights_Workspace_ApplyVariant_RespectsSmartAiAndPreservesMultiWordSelection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-apply-audit-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.SmartAi,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                vm.OutputText = "Важный совет дня";
                var alt = new Alternative { Text = "рекомендация", Explanation = "официальнее" };
                var insight = new WordInsight
                {
                    Word = "advice",
                    Current = "совет",
                    Original = "совет",
                    Alternatives = [alt],
                };
                vm.Insights = [insight];
                vm.InsightsVisible = true;
                vm.PopoverInsight = insight;
                host.UpdateLayout();

                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                // Simulate a multi-word selection while InsightsVisible is true
                outputBox.Focus();
                outputBox.SelectionStart = 0;
                outputBox.SelectionEnd = outputBox.Text!.Length;
                host.UpdateLayout();

                var dummyButton = new Button { DataContext = alt };

                // 1. Smart AI mode MUST invoke Smart AI instead of deleting the entire multi-word selection
                await workspace.ApplyVariantFromControlAsync(dummyButton, fromPopover: false);
                Assert.Equal(1, stub.ApplyCalls);

                // 2. Instant Local mode with a wider multi-word selection must replace ONLY insight.Current ("совет")
                vm.UseSmartInsightApply = false;
                vm.OutputText = "Важный совет дня";
                insight.Current = "совет";
                outputBox.Focus();
                outputBox.SelectionStart = 0;
                outputBox.SelectionEnd = outputBox.Text!.Length;
                host.UpdateLayout();

                await workspace.ApplyVariantFromControlAsync(dummyButton, fromPopover: false);
                Assert.Equal(1, stub.ApplyCalls); // still 1 (no extra AI call)
                Assert.Equal("Важный рекомендация дня", vm.OutputText);

                // 3. Instant Local mode with a repeated word replaces the exact selected occurrence
                vm.OutputText = "совет и совет";
                insight.Current = "совет";
                var secondIndex = vm.OutputText.LastIndexOf("совет", StringComparison.Ordinal);
                outputBox.Focus();
                outputBox.SelectionStart = secondIndex;
                outputBox.SelectionEnd = secondIndex + "совет".Length;
                host.UpdateLayout();

                await workspace.ApplyVariantFromControlAsync(dummyButton, fromPopover: false);
                Assert.Equal("совет и рекомендация", vm.OutputText);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_QuickTranslate_ShowBusyProgressAndExplanationTip()
    {
        var blankAlt = new Alternative { Text = "word", Explanation = "" };
        Assert.Null(blankAlt.ExplanationTip);
        blankAlt.Explanation = "nuance";
        Assert.Equal("nuance", blankAlt.ExplanationTip);

        var dir = Path.Combine(Path.GetTempPath(), "hakata-qwi-busy-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.SmartAi,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var qvm = new QuickTranslateViewModel(svc, coordinator, history);

            qvm.SourceText = "Important advice";
            Assert.True(await qvm.TranslateAsync());
            await qvm.InsightsAsync();
            Assert.False(qvm.ShowBusyProgress);

            var applyGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.ApplyGate = ct =>
            {
                applyEntered.TrySetResult();
                ct.Register(() => applyGate.TrySetCanceled(ct));
                return applyGate.Task;
            };

            var ct = TestContext.Current.CancellationToken;
            var applyTask = qvm.ApplyInsightVariantAsync(qvm.Insights[0], "рекомендация", useAiOverride: true);
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.True(qvm.ApplyInsightBusy);
            Assert.True(qvm.ShowBusyProgress);
            Assert.False(qvm.CanApplyQuickInsight);

            applyGate.TrySetResult("Важная рекомендация");
            Assert.True(await applyTask.WaitAsync(TimeSpan.FromSeconds(2), ct));
            Assert.False(qvm.ApplyInsightBusy);
            Assert.False(qvm.ShowBusyProgress);
            Assert.Equal("Важная рекомендация", qvm.OutputText);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_HistoryDeserialization_SingleInstance_RevertPersistence_AndSearchIndex()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-wi-hist-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            vm.InputText = "Important advice";
            await vm.TranslateAsync();
            await vm.InsightsAsync();
            Assert.Single(vm.Insights);

            // Simulate persisted entry in History while in-memory Insights list is empty:
            // InsightsForPhraseAsync must materialize ONCE so PopoverInsight and Insights[0] are the same instance.
            vm.Insights = [];
            vm.PopoverInsight = null;
            var cached = await vm.InsightsForPhraseAsync("совет", fromOutput: true, openCard: false);
            Assert.NotNull(cached);
            Assert.Single(vm.Insights);
            Assert.Same(vm.Insights[0], vm.PopoverInsight);
            Assert.Same(cached, vm.Insights[0]);

            // HistoryEntry.ExtrasSearchText indexes Current and Note as well
            Assert.Contains("совет", vm.History.Current!.ExtrasSearchText);
            Assert.Contains("Степень формальности", vm.History.Current!.ExtrasSearchText);

            // Apply a variant locally, then revert the whole output: Current must reset to Original AND persist to History
            Assert.True(await vm.ApplyInsightVariantAsync(vm.PopoverInsight, "рекомендация"));
            Assert.Equal("рекомендация", vm.Insights[0].Current);
            Assert.True(vm.Insights[0].CanRevertWord);

            vm.RevertOutputCommand.Execute(null);
            Assert.Equal("Важный совет", vm.OutputText);
            Assert.Equal("совет", vm.Insights[0].Current);
            Assert.False(vm.Insights[0].CanRevertWord);
            Assert.Equal("совет", vm.History.Current!.Insights[0].Current);

            // Applying a whole-text alternative clears stale PopoverInsight and outdated Insights
            vm.PopoverInsight = vm.Insights[0];
            Assert.True(vm.ApplyAlternative("Другой перевод"));
            Assert.Null(vm.PopoverInsight);
            Assert.Empty(vm.Insights);
            Assert.False(vm.InsightsVisible);

            // Clearing OutputText disables CanApplyInsight
            Assert.True(vm.CanApplyInsight);
            vm.OutputText = "   ";
            Assert.False(vm.CanApplyInsight);
            vm.OutputText = "Важный совет";
            Assert.True(vm.CanApplyInsight);

            // Reload insights for the updated translation, then verify "+ More" returning 0 variants surfaces feedback in PopoverStatus
            await vm.InsightsAsync();
            Assert.Single(vm.Insights);
            stub.InsightsGate = _ => Task.FromResult(new List<WordInsight>());
            var addedNone = await vm.MoreInsightVariantsAsync(vm.Insights[0], InsightSteering.Shorter, fromPopover: true);
            Assert.Equal(0, addedNone);
            Assert.True(vm.HasPopoverStatus);
            Assert.False(vm.PopoverFailed);
            stub.InsightsGate = null;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_QuickTranslate_SecretGuard_EmptyFocusPreserve_CancelAndCachedGlossarySync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-qwi-audit2-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                QuickTranslateProtectSecrets = true,
                InsightsApplyMode = InsightApplyMode.SmartAi,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            settings.Options.Glossary.Add(new GlossaryEntry
            {
                Source = "advice",
                Target = "рекомендация",
                Kind = GlossaryRuleKind.TranslateAs,
                From = "en",
                To = "ru",
                Enabled = true,
            });
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var qvm = new QuickTranslateViewModel(svc, coordinator, history);

            qvm.SourceText = "Important advice";
            Assert.True(await qvm.TranslateAsync());
            await qvm.InsightsAsync();
            Assert.Single(qvm.Insights);
            Assert.True(qvm.Insights[0].IsInGlossary);

            // 1. Cached restore from lastEntry.Insights syncs glossary on the exact assigned instances
            qvm.CloseInsightsCommand.Execute(null);
            qvm.Insights = [];
            await qvm.InsightsAsync();
            Assert.Single(qvm.Insights);
            Assert.True(qvm.Insights[0].IsInGlossary);
            Assert.Equal("совет", qvm.Insights[0].Original);

            // 2. Focused lookup returning 0 items preserves existing Insights instead of wiping them
            stub.InsightsGate = _ => Task.FromResult(new List<WordInsight>());
            await qvm.InsightsForPhraseAsync("unknownword", fromOutput: false);
            Assert.Single(qvm.Insights);
            Assert.True(qvm.HasInsightsStatus);
            stub.InsightsGate = null;

            // 3. Cancelling an in-flight Smart AI apply preserves InsightsVisible and existing Insights
            var ct = TestContext.Current.CancellationToken;
            var applyGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.ApplyGate = token =>
            {
                applyEntered.TrySetResult();
                token.Register(() => applyGate.TrySetCanceled(token));
                return applyGate.Task;
            };
            var pendingApply = qvm.ApplyInsightVariantAsync(qvm.Insights[0], "рекомендация", useAiOverride: true);
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.True(qvm.ApplyInsightBusy);

            qvm.CancelCommand.Execute(null);
            Assert.False(await pendingApply.WaitAsync(TimeSpan.FromSeconds(2), ct));
            Assert.False(qvm.ApplyInsightBusy);
            Assert.True(qvm.InsightsVisible);
            Assert.Single(qvm.Insights);
            stub.ApplyGate = null;

            // 4. Smart AI apply must NOT leak output containing a secret token to a remote provider
            var callsBeforeSecret = stub.ApplyCalls;
            qvm.OutputText = "Токен ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD и совет";
            Assert.False(await qvm.ApplyInsightVariantAsync(qvm.Insights[0], "рекомендация", useAiOverride: true));
            Assert.Equal(callsBeforeSecret, stub.ApplyCalls);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void WordInsights_InsightMatcher_SelectionWhitespaceAndDefensiveChecks()
    {
        // Double-click selection often includes a trailing space: preserve it and capitalize cleanly
        Assert.True(InsightMatcher.TryApplyVariant("Hello world", new WordInsight { Current = "Hello" }, "greetings", 0, 6, out var selRes));
        Assert.Equal("Greetings world", selRes.UpdatedText);

        // Defensive checks: empty candidate or text never matches
        Assert.False(InsightMatcher.TryFindBounded("Hello", "", StringComparison.Ordinal, out _));
        Assert.False(InsightMatcher.TryFindBounded("", "Hello", StringComparison.Ordinal, out _));

        // Trims whitespace on Current and ignores null alternatives
        var noisy = new WordInsight
        {
            Word = "advice",
            Current = "  совет  ",
            Alternatives = [null!, new Alternative { Text = "  рекомендация  " }],
        };
        Assert.True(InsightMatcher.TryApplyVariant("Важный совет дня", noisy, "рекомендация", 0, 0, out var noisyRes));
        Assert.Equal("Важный рекомендация дня", noisyRes.UpdatedText);
    }

    [AvaloniaFact]
    public async Task WordInsights_Workspace_PillHidesOnFocusLoss_AndSecretBlockDoesNotOpenPopover()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-pill-focus-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                ProtectSecretsInMainWindow = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                host.UpdateLayout();

                var inputBox = workspace.FindControl<TextBox>("InputBox")!;
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                var outputPill = workspace.FindControl<Button>("OutputSelectionNuancePill")!;
                var popup = workspace.FindControl<Avalonia.Controls.Primitives.Popup>("WordInsightPopup")!;

                var start = outputBox.Text!.IndexOf("совет", StringComparison.Ordinal);
                outputBox.Focus();
                outputBox.SelectionStart = start;
                outputBox.SelectionEnd = start + "совет".Length;
                host.UpdateLayout();
                Assert.True(outputPill.IsVisible);

                // Moving focus away to InputBox must hide OutputBox's floating pill
                inputBox.Focus();
                inputBox.SelectionStart = 0;
                inputBox.SelectionEnd = 0;
                host.UpdateLayout();
                Assert.False(outputPill.IsVisible);

                // Pressing Ctrl+I while InputBox is focused with NO selection must NOT hijack the old OutputBox selection
                Assert.True(await workspace.TriggerInsightsShortcutAsync());
                host.UpdateLayout();
                Assert.False(popup.IsOpen);
                Assert.True(vm.InsightsVisible);
                var callsBeforeSecret = stub.InsightsCalls;

                // Secret-blocked output must never open an empty/stale popover for an uncached word
                vm.OutputText = "Токен ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD совет";
                host.UpdateLayout();
                var secStart = outputBox.Text!.IndexOf("Токен", StringComparison.Ordinal);
                outputBox.Focus();
                outputBox.SelectionStart = secStart;
                outputBox.SelectionEnd = secStart + "Токен".Length;
                host.UpdateLayout();

                await workspace.TriggerInsightsShortcutAsync();
                host.UpdateLayout();
                Assert.False(popup.IsOpen);
                Assert.Equal(callsBeforeSecret, stub.InsightsCalls);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public async Task WordInsights_UxCohesion_MutualExclusion_Toggle_Auditioning_AndQuickRevert()
    {
        // NoteTip suppresses blank tooltips
        var noteInsight = new WordInsight { Word = "w", Note = "" };
        Assert.Null(noteInsight.NoteTip);
        noteInsight.Note = "Context nuance";
        Assert.Equal("Context nuance", noteInsight.NoteTip);

        var dir = Path.Combine(Path.GetTempPath(), "hakata-ux-cohesion-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                await vm.InsightsAsync();
                host.UpdateLayout();

                Assert.True(vm.InsightsVisible);
                var callsAfterInitial = stub.InsightsCalls;

                // 1. Clicking InsightsAsync while already visible toggles card CLOSED with 0 extra provider calls
                await vm.InsightsAsync();
                Assert.False(vm.InsightsVisible);
                Assert.Equal(callsAfterInitial, stub.InsightsCalls);

                // Calling again re-opens cached card with 0 provider calls
                await vm.InsightsAsync();
                Assert.True(vm.InsightsVisible);
                Assert.Equal(callsAfterInitial, stub.InsightsCalls);

                // 2. Mutual exclusion: opening popover automatically collapses the bottom card (no duplicate views)
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                var outputPill = workspace.FindControl<Button>("OutputSelectionNuancePill")!;
                var popup = workspace.FindControl<Avalonia.Controls.Primitives.Popup>("WordInsightPopup")!;

                var start = outputBox.Text!.IndexOf("совет", StringComparison.Ordinal);
                outputBox.Focus();
                outputBox.SelectionStart = start;
                outputBox.SelectionEnd = start + "совет".Length;
                host.UpdateLayout();

                Assert.True(await workspace.TriggerInsightsShortcutAsync());
                host.UpdateLayout();
                Assert.True(popup.IsOpen);
                Assert.False(vm.InsightsVisible);
                Assert.Single(vm.Insights); // cached list preserved!

                // While popup is open for "совет", selecting "совет" keeps pill hidden; selecting "Важный" offers pill
                Assert.False(outputPill.IsVisible);
                var otherStart = outputBox.Text!.IndexOf("Важный", StringComparison.Ordinal);
                outputBox.SelectionStart = otherStart;
                outputBox.SelectionEnd = otherStart + "Важный".Length;
                host.UpdateLayout();
                Assert.True(outputPill.IsVisible);

                // 3. Auditioning variants inside the popover keeps it open and drives PopoverBusy in Smart AI mode
                var variant = vm.PopoverInsight!.Alternatives[0];
                var dummyBtn = new Button { DataContext = variant };
                await workspace.ApplyVariantFromControlAsync(dummyBtn, fromPopover: true);
                Assert.True(popup.IsOpen);
                Assert.Equal("рекомендация", vm.PopoverInsight.Current);
                Assert.True(vm.PopoverInsight.CanRevertWord);

                // Smart AI apply from inside popover drives PopoverBusy (and hides footer progress bar)
                var ct = TestContext.Current.CancellationToken;
                var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                stub.ApplyGate = token =>
                {
                    entered.TrySetResult();
                    token.Register(() => gate.TrySetCanceled(token));
                    return gate.Task;
                };
                var applyTask = vm.ApplyInsightVariantAsync(vm.PopoverInsight, "подсказка", useAiOverride: true, fromPopover: true);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                Assert.True(vm.PopoverBusy);
                Assert.False(vm.ShowFooterProgress);
                gate.TrySetResult("Важная подсказка");
                Assert.True(await applyTask.WaitAsync(TimeSpan.FromSeconds(2), ct));
                Assert.False(vm.PopoverBusy);
                stub.ApplyGate = null;

                Assert.True(await vm.RevertInsightWordAsync(vm.PopoverInsight, useAiOverride: true, fromPopover: true));
                Assert.Equal("Важный совет", vm.OutputText);
                Assert.Equal("", vm.PopoverStatus);
                Assert.False(vm.PopoverInsight.CanRevertWord);

                // Opening the bottom card automatically closes the popover
                vm.InsightsVisible = true;
                host.UpdateLayout();
                Assert.False(popup.IsOpen);

                // 3b. Inspecting a row from the compact overview card opens the popover under the phrase at 0 API calls
                var callsBeforeInspect = stub.InsightsCalls;
                workspace.InspectInsightInPopover(vm.Insights[0]);
                host.UpdateLayout();
                Assert.True(popup.IsOpen);
                Assert.False(vm.InsightsVisible);
                Assert.Equal(callsBeforeInspect, stub.InsightsCalls);
                Assert.True(workspace.LastPopoverAnchorRect.HasValue);
                workspace.TryCloseWordInsightPopover();
            }
            finally
            {
                host.Close();
            }

            // 3c. Smart full-text scan: inspecting 1 word via popover then clicking toolbar Key nuances scans full text and merges
            vm.InputText = "Important advice";
            await vm.TranslateAsync();
            var singleFocused = await vm.InsightsForPhraseAsync("Important", fromOutput: false, openCard: false);
            Assert.NotNull(singleFocused);
            Assert.Single(vm.Insights);
            Assert.False(vm.HasMultipleInsights);
            Assert.Equal("Key nuances · 1", vm.InsightsOverviewHeader);
            var callsBeforeFullScan = stub.InsightsCalls;

            await vm.InsightsAsync(); // runs full scan because only 1 focused phrase was loaded so far
            Assert.Equal(callsBeforeFullScan + 1, stub.InsightsCalls);
            Assert.True(vm.InsightsVisible);
            Assert.Equal(2, vm.Insights.Count); // merged full-scan ("advice") + previously inspected ("Important")
            Assert.True(vm.HasMultipleInsights);
            Assert.Equal("Key nuances · 2", vm.InsightsOverviewHeader);
            Assert.Equal("All nuances (2)", vm.AllInsightsLinkLabel);

            // Subsequent click toggles closed at 0 tokens
            await vm.InsightsAsync();
            Assert.False(vm.InsightsVisible);
            Assert.Equal(callsBeforeFullScan + 1, stub.InsightsCalls);

            // 4. Quick Translate: toolbar toggle closes strip at 0 tokens + single-word revert restores Original
            using var qvm = new QuickTranslateViewModel(svc, coordinator, history);
            qvm.SourceText = "Important advice";
            Assert.True(await qvm.TranslateAsync());
            await qvm.InsightsAsync();
            Assert.True(qvm.InsightsVisible);
            var qCalls = stub.InsightsCalls;

            await qvm.InsightsAsync(); // toggles closed, 0 calls
            Assert.False(qvm.InsightsVisible);
            Assert.Equal(qCalls, stub.InsightsCalls);

            await qvm.InsightsAsync(); // re-opens from cache, 0 calls
            Assert.True(qvm.InsightsVisible);
            Assert.Equal(qCalls, stub.InsightsCalls);

            Assert.True(await qvm.ApplyInsightVariantAsync(qvm.Insights[0], "рекомендация", useAiOverride: false));
            Assert.Equal("Важный рекомендация", qvm.OutputText);
            Assert.True(qvm.Insights[0].CanRevertWord);

            Assert.True(await qvm.RevertInsightWordAsync(qvm.Insights[0], useAiOverride: false));
            Assert.Equal("Важный совет", qvm.OutputText);
            Assert.False(qvm.Insights[0].CanRevertWord);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void InsightUnderlineLayer_HitTest_PrioritizesActiveOverAppliedOverAvailable()
    {
        var layer = new InsightUnderlineLayer();
        var availInsight = new WordInsight { Word = "a", Current = "a", Original = "a" };
        var appliedInsight = new WordInsight { Word = "b", Current = "b2", Original = "b" };
        var activeInsight = new WordInsight { Word = "c", Current = "c", Original = "c" };
        var separateInsight = new WordInsight { Word = "d", Current = "d", Original = "d" };

        var sharedRect = new Rect(10, 10, 60, 18);
        var separateRect = new Rect(120, 10, 50, 18);

        layer.SetMarks(
        [
            new InsightMark([sharedRect], InsightMarkKind.Available, availInsight),
            new InsightMark([sharedRect], InsightMarkKind.Applied, appliedInsight),
            new InsightMark([sharedRect], InsightMarkKind.Active, activeInsight),
            new InsightMark([separateRect], InsightMarkKind.Available, separateInsight),
        ]);

        Assert.Equal(4, layer.Marks.Count);
        Assert.True(layer.TryHitTest(new Point(25, 20), out var hitOverlap));
        Assert.Same(activeInsight, hitOverlap);

        Assert.True(layer.TryHitTest(new Point(135, 20), out var hitSeparate));
        Assert.Same(separateInsight, hitSeparate);

        Assert.False(layer.TryHitTest(new Point(250, 20), out var hitMiss));
        Assert.Null(hitMiss);

        // Removing Active leaves Applied as highest priority on the shared rect
        layer.SetMarks(
        [
            new InsightMark([sharedRect], InsightMarkKind.Available, availInsight),
            new InsightMark([sharedRect], InsightMarkKind.Applied, appliedInsight),
        ]);
        Assert.True(layer.TryHitTest(new Point(25, 20), out var hitApplied));
        Assert.Same(appliedInsight, hitApplied);

        layer.SetMarks(null);
        Assert.Empty(layer.Marks);
        Assert.False(layer.TryHitTest(new Point(25, 20), out _));
    }

    [AvaloniaFact]
    public async Task WordInsights_InlineUnderlines_TrackAvailableAppliedActiveRevertAndStale()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-underlines-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 500, Content = workspace };
            host.Show();
            try
            {
                var outLayer = workspace.FindControl<InsightUnderlineLayer>("OutputInsightUnderlines")!;
                var inLayer = workspace.FindControl<InsightUnderlineLayer>("InputInsightUnderlines")!;

                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                await vm.InsightsAsync();
                host.UpdateLayout();
                workspace.RefreshInsightUnderlinesNow();

                // 1. Initial insight shows as Available in output, nothing paired in input yet
                var initialMark = Assert.Single(outLayer.Marks);
                Assert.Equal(InsightMarkKind.Available, initialMark.Kind);
                Assert.Equal("совет", initialMark.Insight.Current);
                Assert.NotEmpty(initialMark.LineRects);
                Assert.Empty(inLayer.Marks);

                // 2. Applying an alternative upgrades output underline to Applied (solid green)
                Assert.True(await vm.ApplyInsightVariantAsync(vm.Insights[0], "рекомендация", useAiOverride: false));
                host.UpdateLayout();
                workspace.RefreshInsightUnderlinesNow();

                var appliedMark = Assert.Single(outLayer.Marks);
                Assert.Equal(InsightMarkKind.Applied, appliedMark.Kind);
                Assert.Equal("рекомендация", appliedMark.Insight.Current);
                Assert.NotEmpty(appliedMark.LineRects);
                Assert.Empty(inLayer.Marks);

                // 3. Opening the popover marks output phrase Active AND pairs the source phrase in InputBox
                workspace.InspectInsightInPopover(vm.Insights[0]);
                host.UpdateLayout();
                workspace.RefreshInsightUnderlinesNow();

                var activeOutMark = Assert.Single(outLayer.Marks);
                Assert.Equal(InsightMarkKind.Active, activeOutMark.Kind);
                Assert.NotEmpty(activeOutMark.LineRects);

                var activeInMark = Assert.Single(inLayer.Marks);
                Assert.Equal(InsightMarkKind.Active, activeInMark.Kind);
                Assert.Equal("advice", activeInMark.Insight.Word);
                Assert.NotEmpty(activeInMark.LineRects);

                // 4. Closing popover + reverting returns output underline to Available and clears input pairing
                workspace.TryCloseWordInsightPopover();
                Assert.True(await vm.RevertInsightWordAsync(vm.Insights[0], useAiOverride: false));
                host.UpdateLayout();
                workspace.RefreshInsightUnderlinesNow();

                var revertedMark = Assert.Single(outLayer.Marks);
                Assert.Equal(InsightMarkKind.Available, revertedMark.Kind);
                Assert.Equal("совет", revertedMark.Insight.Current);
                Assert.Empty(inLayer.Marks);

                // 5. Editing source input marks translation stale and hides all underlines
                vm.InputText = "Important advice edited";
                Assert.True(vm.IsStale);
                host.UpdateLayout();
                workspace.RefreshInsightUnderlinesNow();

                Assert.Empty(outLayer.Marks);
                Assert.Empty(inLayer.Marks);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public async Task WordInsights_MaxUiUx_KeyboardFlowCaretCtrlIHoverPairingAndIndicators()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-maxux-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 960, Height = 540, Content = workspace };
            host.Show();
            try
            {
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                var outLayer = workspace.FindControl<InsightUnderlineLayer>("OutputInsightUnderlines")!;
                var inLayer = workspace.FindControl<InsightUnderlineLayer>("InputInsightUnderlines")!;
                var popup = workspace.FindControl<Avalonia.Controls.Primitives.Popup>("WordInsightPopup")!;
                var pillLabel = workspace.FindControl<TextBlock>("OutputSelectionNuanceLabel")!;

                vm.InputText = "Important advice";
                await vm.TranslateAsync();

                // Load 2 insights ("Important" via focused lookup + "advice" via full scan)
                await vm.InsightsForPhraseAsync("Important", fromOutput: false, openCard: false);
                await vm.InsightsAsync();
                host.UpdateLayout();

                Assert.Equal(2, vm.Insights.Count);
                Assert.True(vm.InsightsVisible);
                Assert.False(vm.HasCachedInsightsIndicator); // hidden while overview card is open
                Assert.False(vm.HasAppliedInsightEdits);
                Assert.Equal("1", vm.Insights[0].Alternatives[0].ShortcutLabel);

                // Collapse overview card -> toolbar dot lights up
                vm.InsightsVisible = false;
                Assert.True(vm.HasCachedInsightsIndicator);

                // 1. Live hover pairing over underlined output phrase lights up paired source phrase + preview tooltip
                var adviceInsight = vm.Insights.Single(i => i.Word == "advice");
                var importantInsight = vm.Insights.Single(i => i.Word == "Important");
                workspace.SetHoveredOutputUnderline(adviceInsight);
                host.UpdateLayout();
                workspace.RefreshInsightUnderlinesNow();

                var pairedOnHover = Assert.Single(inLayer.Marks);
                Assert.Equal(InsightMarkKind.Active, pairedOnHover.Kind);
                Assert.Equal("advice", pairedOnHover.Insight.Word);
                Assert.Contains("рекомендация", Views.Main.TranslationWorkspace.FormatUnderlineTip(adviceInsight));
                workspace.SetHoveredOutputUnderline(null);
                workspace.RefreshInsightUnderlinesNow();
                Assert.Empty(inLayer.Marks);

                // 2. Cache-aware selection pill label: cached phrase shows "Variants (1)"
                var advicePos = outputBox.Text!.IndexOf("совет", StringComparison.Ordinal);
                outputBox.Focus();
                outputBox.SelectionStart = advicePos;
                outputBox.SelectionEnd = advicePos + "совет".Length;
                host.UpdateLayout();
                Assert.Equal("Variants (1)", pillLabel.Text);

                // Uncached slice falls back to plain "Variants"
                outputBox.SelectionStart = 0;
                outputBox.SelectionEnd = 3;
                host.UpdateLayout();
                Assert.Equal("Variants", pillLabel.Text);

                // 3. Caret-aware Ctrl+I (no selection!) opens popover for the underlined phrase under caret at 0 calls
                var callsBeforeCaret = stub.InsightsCalls;
                outputBox.SelectionStart = advicePos + 2;
                outputBox.SelectionEnd = advicePos + 2;
                outputBox.CaretIndex = advicePos + 2;
                Assert.True(await workspace.TriggerInsightsShortcutAsync());
                host.UpdateLayout();

                Assert.True(popup.IsOpen);
                Assert.Same(adviceInsight, vm.PopoverInsight);
                Assert.Equal(callsBeforeCaret, stub.InsightsCalls);
                Assert.True(vm.CanStepPopoverInsights);
                Assert.EndsWith("/ 2", vm.PopoverStepLabel);

                // 4. Keyboard flow: Right steps to next insight ("Important"), Down selects variant 0, D1 applies it
                var beforeStep = vm.PopoverStepLabel;
                Assert.True(workspace.HandlePopoverKeyDown(Key.Right, KeyModifiers.None, fromPopoverFocus: true));
                host.UpdateLayout();
                workspace.RefreshInsightUnderlinesNow();

                Assert.Same(importantInsight, vm.PopoverInsight);
                Assert.NotEqual(beforeStep, vm.PopoverStepLabel);
                var pairedImportant = Assert.Single(inLayer.Marks);
                Assert.Equal("Important", pairedImportant.Insight.Word);

                Assert.True(workspace.HandlePopoverKeyDown(Key.Down, KeyModifiers.None, fromPopoverFocus: true));
                Assert.True(importantInsight.Alternatives[0].IsKeyboardSelected);

                Assert.True(workspace.HandlePopoverKeyDown(Key.D1, KeyModifiers.None, fromPopoverFocus: true));
                host.UpdateLayout();
                Assert.True(importantInsight.CanRevertWord);
                Assert.Equal("Ценный", importantInsight.Current);
                Assert.True(vm.HasAppliedInsightEdits);
                Assert.Equal("Key nuances · 2 · 1 edited", vm.InsightsOverviewHeader);

                // 5. Dragging the popover parks it at the user's chosen coordinates (preserved across stepping) and double-click resets it
                workspace.SetPopoverDraggedPosition(new Point(240, 180));
                host.UpdateLayout();
                Assert.Equal(new Point(240, 180), workspace.PopoverDraggedPosition);
                Assert.Equal(new Rect(240, 180, 1, 1), workspace.LastPopoverAnchorRect);

                // Reset snaps back to the phrase anchor
                workspace.ResetPopoverPosition();
                host.UpdateLayout();
                Assert.Null(workspace.PopoverDraggedPosition);
                Assert.NotEqual(new Rect(240, 180, 1, 1), workspace.LastPopoverAnchorRect);

                // 6. Do-Not-Translate glossary lock updates IsDoNotTranslate flag
                Assert.True(vm.SaveInsightDoNotTranslate(importantInsight));
                Assert.True(importantInsight.IsDoNotTranslate);
                // Toggling again removes the rule cleanly
                Assert.True(vm.SaveInsightDoNotTranslate(importantInsight));
                Assert.False(importantInsight.IsDoNotTranslate);

                // 7. Escape closes popover and clears keyboard highlight
                Assert.True(workspace.HandlePopoverKeyDown(Key.Escape, KeyModifiers.None, fromPopoverFocus: true));
                Assert.False(popup.IsOpen);
                Assert.False(importantInsight.Alternatives[0].IsKeyboardSelected);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_UxAuditFixes_QuietAutoInsights_ActiveVariantNoOp_SmartDiff_AndFullScanRestore()
    {
        // 1. Smart AI diff extracts inflected phrases while keeping exact matches clean
        Assert.Equal("рекомендация", RenderedIn(
            "Это важный совет.", "Это важная рекомендация.", "рекомендация").Text);
        Assert.Equal("рекомендаций", RenderedIn(
            "У меня нет ценных советов.", "У меня нет ценных рекомендаций.", "рекомендация").Text);
        Assert.Equal("Рекомендация", RenderedIn(
            "Совет хороший.", "Рекомендация хорошая.", "рекомендация").Text);

        // 2. CanRevertWord ignores case-only differences
        var caseInsight = new WordInsight { Word = "Important", Original = "Важный", Current = "важный" };
        Assert.False(caseInsight.CanRevertWord);

        // 3. AutoInsightsModelMode normalizes and round-trips through SettingsViewModel
        var dir = Path.Combine(Path.GetTempPath(), "hakata-ux-audit-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                AutoInsights = true,
                AutoInsightsMaxChars = 200,
                AutoInsightsModel = (AutoInsightsModelMode)99,
                Tier = QualityTier.Best,
                BasicModel = "fast-basic-model",
                BestModel = "deep-best-model",
                InsightsApplyMode = InsightApplyMode.SmartAi,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "default-model" }],
            };
            SettingsNormalizer.Normalize(settings);
            Assert.Equal(AutoInsightsModelMode.ActiveTier, settings.AutoInsightsModel);

            var svc = new SettingsService(settings);
            using (var svm = new SettingsViewModel(svc))
            {
                Assert.True(svm.IsAutoInsightsActiveTier);
                svm.SelectAutoInsightsBasicFastCommand.Execute(null);
                Assert.True(svm.IsDirty);
                Assert.True(svm.IsAutoInsightsBasicFast);
                svm.SelectAutoInsightsActiveTierCommand.Execute(null);
                Assert.False(svm.IsDirty);
                svm.SelectAutoInsightsBasicFastCommand.Execute(null);
                svm.SaveCommand.Execute(null);
                Assert.False(svm.IsDirty);
                Assert.Equal(AutoInsightsModelMode.BasicFast, settings.AutoInsightsModel);
            }

            // 4. Quiet AutoInsights does NOT block ExtrasEnabled / IsExtraBusy and routes to BasicFast when configured
            var history = new History(dir);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var ct = TestContext.Current.CancellationToken;
            var autoGate = new TaskCompletionSource<List<WordInsight>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var autoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.InsightsGate = token =>
            {
                autoEntered.TrySetResult();
                token.Register(() => autoGate.TrySetCanceled(token));
                return autoGate.Task;
            };

            vm.InputText = "Important advice";
            await vm.TranslateAsync();
            await autoEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

            // Quiet background scan must NOT lock toolbar buttons or spin footer progress!
            Assert.False(vm.IsExtraBusy);
            Assert.True(vm.ExtrasEnabled);
            Assert.False(vm.ShowProgress);
            Assert.Equal("fast-basic-model", stub.LastRouteOverride?.Model);

            // Clicking Key nuances while quiet scan is in flight promotes it to visible with 0 extra API calls
            var callsBeforePromote = stub.InsightsCalls;
            await vm.InsightsAsync();
            Assert.Equal(callsBeforePromote, stub.InsightsCalls);
            Assert.True(vm.InsightsVisible);
            Assert.True(vm.IsExtraBusy);

            autoGate.TrySetResult([
                new WordInsight
                {
                    Word = "advice",
                    Current = "совет",
                    Original = "совет",
                    Alternatives = [new Alternative { Text = "рекомендация", Explanation = "формальнее" }],
                },
            ]);
            await vm.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);
            for (var i = 0; i < 20 && vm.IsExtraBusy; i++) await Task.Delay(10, ct);
            stub.InsightsGate = null;

            Assert.False(vm.IsExtraBusy);
            Assert.Single(vm.Insights);
            Assert.True(vm.Insights[0].FromFullScan);

            // 5. Clicking an already-active variant makes 0 API calls (Smart AI and Instant Local)
            stub.ApplyGate = _ => Task.FromResult("Важная рекомендация");
            Assert.True(await vm.ApplyInsightVariantAsync(vm.Insights[0], "рекомендация", useAiOverride: true));
            Assert.Equal(1, stub.ApplyCalls);
            Assert.Equal("рекомендация", vm.Insights[0].Current);

            Assert.False(await vm.ApplyInsightVariantAsync(vm.Insights[0], "рекомендация", useAiOverride: true));
            Assert.Equal(1, stub.ApplyCalls); // no redundant paid call!
            Assert.Equal(-1, vm.ApplyInsightVariant(vm.Insights[0], "рекомендация", 0, 0));
            stub.ApplyGate = null;

            // 6. Restoring a history entry with 1 full-scan insight reopens at 0 API calls
            var entry = vm.History.Current!;
            var callsBeforeRestore = stub.InsightsCalls;
            vm.History.SelectedEntry = entry; // Restore(entry)
            vm.InsightsVisible = false;
            await vm.InsightsAsync();
            Assert.True(vm.InsightsVisible);
            Assert.Equal(callsBeforeRestore, stub.InsightsCalls);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_UxAuditFixes_GlossaryToggleSpecificity_PunctuationCache_AndQuickTranslateParity()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-ux-audit2-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            // Pre-seed wildcard rule (* -> ru) for "advice" -> "наставление"
            settings.Options.Glossary.Add(new GlossaryEntry
            {
                Source = "advice",
                Target = "наставление",
                Kind = GlossaryRuleKind.TranslateAs,
                From = "",
                To = "ru",
                Enabled = true,
            });
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            vm.InputText = "Important advice.";
            await vm.TranslateAsync();
            await vm.InsightsAsync();

            var insight = vm.Insights[0];
            var alt = insight.Alternatives[0]; // "рекомендация"

            // Punctuation-trimmed cache hits
            Assert.Same(insight, vm.FindCachedInsightForPhrase("совет.", fromOutput: true));
            Assert.Same(insight, vm.FindCachedInsightForPhrase("«advice»", fromOutput: false));

            // Specific en -> ru glossary rule overrides wildcard * -> ru in SyncGlossaryState
            Assert.True(vm.SaveInsightToGlossary(insight, alt));
            Assert.True(alt.IsInGlossary);
            Assert.True(insight.IsInGlossary);

            // Clicking again toggles off the en -> ru rule cleanly
            Assert.True(vm.SaveInsightToGlossary(insight, alt));
            Assert.False(alt.IsInGlossary);

            // Quick Translate parity: phrase lookup followed by lightbulb runs full scan and merges
            using var qvm = new QuickTranslateViewModel(svc, coordinator, history);
            qvm.SourceText = "Important advice";
            Assert.True(await qvm.TranslateAsync());

            await qvm.InsightsForPhraseAsync("Important", fromOutput: false);
            Assert.Single(qvm.Insights);
            var callsAfterFocus = stub.InsightsCalls;

            await qvm.InsightsAsync(); // full scan merges "advice" + "Important"
            Assert.Equal(callsAfterFocus + 1, stub.InsightsCalls);
            Assert.Equal(2, qvm.Insights.Count);
            qvm.InsightsVisible = false;
            Assert.Contains("2", qvm.QuickInsightsTip);
            qvm.InsightsVisible = true;

            // PromoteInsightToTop moves clicked word to index 0
            var second = qvm.Insights[1];
            qvm.PromoteInsightToTop(second);
            Assert.Same(second, qvm.Insights[0]);

            // Quick Translate local apply honors explicit selection for repeated word and ignores active variant
            qvm.OutputText = "совет и совет";
            var adviceItem = qvm.Insights.Single(i => i.Word == "advice");
            adviceItem.Current = "совет";
            var secondIdx = qvm.OutputText.LastIndexOf("совет", StringComparison.Ordinal);
            Assert.True(await qvm.ApplyInsightVariantAsync(adviceItem, "рекомендация", useAiOverride: false,
                selectionStart: secondIdx, selectionEnd: secondIdx + "совет".Length));
            Assert.Equal("совет и рекомендация", qvm.OutputText);

            // Already-active variant is a no-op
            var applyBefore = stub.ApplyCalls;
            Assert.False(await qvm.ApplyInsightVariantAsync(adviceItem, "рекомендация", useAiOverride: true));
            Assert.Equal(applyBefore, stub.ApplyCalls);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public async Task WordInsights_UxAuditFixes_PopoverEnterDoesNotHijackButtons_AndLongScrollInspectStaysOpen()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-ux-audit3-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 900, Height = 320, Content = workspace };
            host.Show();
            try
            {
                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                await vm.InsightsAsync();
                // Simulate long multiline output scrolled down to the bottom card
                vm.OutputText = "Важный совет\n" + string.Join("\n", Enumerable.Repeat("Дополнительная строка перевода.", 25));
                vm.InsightsVisible = true;
                host.UpdateLayout();

                var outputScroll = workspace.FindControl<ScrollViewer>("OutputScroll")!;
                outputScroll.Offset = new Vector(0, 300);
                host.UpdateLayout();

                workspace.InspectInsightInPopover(vm.Insights[0]);
                host.UpdateLayout();

                var popup = workspace.FindControl<Avalonia.Controls.Primitives.Popup>("WordInsightPopup")!;
                Assert.True(popup.IsOpen);
                Assert.False(vm.InsightsVisible);

                // Moving the host window keeps the popover open
                workspace.HandleHostWindowPositionChanged();
                Assert.True(popup.IsOpen);

                // Focusing a non-variant button inside popover (e.g. ClosePopoverButton) must NOT be hijacked by Enter
                var popoverRoot = workspace.FindControl<StackPanel>("WordInsightPopoverRoot")!;
                var closeBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popoverRoot)
                    .OfType<Button>().FirstOrDefault(b => !b.Classes.Contains("insightVariantApply"));
                Assert.NotNull(closeBtn);
                closeBtn.Focus();
                Assert.False(workspace.HandlePopoverKeyDown(Key.Enter, KeyModifiers.None, fromPopoverFocus: true, source: closeBtn));

                workspace.TryCloseWordInsightPopover();
                Assert.False(popup.IsOpen);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_Round2Fixes_MergePreservesEdits_ManualUndoSync_StepBusyGuard_AndQuickCloseStatus()
    {
        // 1. MergeFocusedInsights preserves Original, ActiveVariant, and prior steered alternatives
        var prior = new WordInsight
        {
            Word = "Important",
            Original = "Важный",
            Current = "ценный",
            ActiveVariant = "ценный",
            Alternatives =
            [
                new Alternative { Text = "ценный", Explanation = "initial" },
                new Alternative { Text = "значимый", Explanation = "steered formal" },
            ],
        };
        var incoming = new WordInsight
        {
            Word = "Important",
            Original = "ценный",
            Current = "ценный",
            Alternatives = [new Alternative { Text = "существенный", Explanation = "new scan" }],
        };
        var merged = TranslateViewModel.MergeFocusedInsights([prior], [incoming]);
        var combined = Assert.Single(merged);
        Assert.Equal("Важный", combined.Original);
        Assert.True(combined.CanRevertWord);
        Assert.Equal("ценный", combined.ActiveVariant);
        Assert.Contains(combined.Alternatives, a => a.Text == "значимый");
        Assert.Contains(combined.Alternatives, a => a.Text == "существенный");

        var dir = Path.Combine(Path.GetTempPath(), "hakata-r2-vm-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            vm.InputText = "Important advice";
            await vm.TranslateAsync();
            await vm.InsightsForPhraseAsync("Important", fromOutput: false, openCard: false);
            await vm.InsightsAsync();
            Assert.Equal(2, vm.Insights.Count);

            // 2. Manual OutputText edit (Ctrl+Z back to original) automatically clears CanRevertWord / edited state
            var advice = vm.Insights.Single(i => i.Word == "advice");
            Assert.True(await vm.ApplyInsightVariantAsync(advice, "рекомендация", useAiOverride: false));
            Assert.True(advice.CanRevertWord);
            Assert.True(vm.HasAppliedInsightEdits);

            vm.OutputText = "Важный совет"; // simulates manual edit / Ctrl+Z
            Assert.False(advice.CanRevertWord);
            Assert.Equal("совет", advice.Current);
            Assert.False(vm.HasAppliedInsightEdits);
            vm.CommitOutputEdit();
            var persistedAdvice = history.Entries.First().Insights.Single(i => i.Word == "advice");
            Assert.False(persistedAdvice.CanRevertWord);
            Assert.Equal("совет", persistedAdvice.Current);

            // 3. StepPopoverInsight is blocked while PopoverBusy is true
            vm.PopoverInsight = vm.Insights[0];
            Assert.True(vm.CanStepPopoverNow);
            vm.PopoverBusy = true;
            Assert.False(vm.CanStepPopoverNow);
            Assert.Null(vm.StepPopoverInsight(1));
            vm.PopoverBusy = false;

            // 4. Quick Translate: manual Ctrl+Z sync, CloseInsights resets "Applying variant..." status, and cached open works without provider
            using var qvm = new QuickTranslateViewModel(svc, coordinator, history);
            qvm.SourceText = "Important advice";
            Assert.True(await qvm.TranslateAsync());
            await qvm.InsightsAsync();

            var qAdvice = Assert.Single(qvm.Insights);
            Assert.True(await qvm.ApplyInsightVariantAsync(qAdvice, "рекомендация", useAiOverride: false));
            Assert.True(qAdvice.CanRevertWord);
            qvm.OutputText = "Важный совет"; // manual undo
            Assert.False(qAdvice.CanRevertWord);

            // CloseInsights mid-apply must clear stuck "Applying variant..." status
            var ct = TestContext.Current.CancellationToken;
            var applyGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.ApplyGate = token =>
            {
                applyEntered.TrySetResult();
                token.Register(() => applyGate.TrySetCanceled(token));
                return applyGate.Task;
            };
            var applyTask = qvm.ApplyInsightVariantAsync(qAdvice, "рекомендация", useAiOverride: true);
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.Equal(Loc.T("VM_Translate_ApplyingVariant"), qvm.Status);
            qvm.CloseInsightsCommand.Execute(null);
            Assert.Equal(Loc.T("VM_Translate_VariantApplyCancelled"), qvm.Status);
            Assert.False(await applyTask.WaitAsync(TimeSpan.FromSeconds(2), ct));
            stub.ApplyGate = null;

            // Opening cached insights still works even when no provider is configured
            settings.Providers.Clear();
            qvm.InsightsVisible = false;
            Assert.True(qvm.InsightsCommand.CanExecute(null));
            Assert.True(qvm.CanOpenPhraseInsights("совет", fromOutput: true));
            Assert.False(qvm.CanOpenPhraseInsights("неизвестное", fromOutput: true));
            await qvm.InsightsAsync();
            Assert.True(qvm.InsightsVisible);

            // Clearing Quick Translate output closes the visible insights strip
            qvm.OutputText = "";
            Assert.False(qvm.InsightsVisible);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public async Task WordInsights_Round2Fixes_RepeatedWordAnchor_MetaAltGrGuard_EmptyOutputClose_AndDraggedClamp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-r2-ui-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 960, Height = 520, Content = workspace };
            host.Show();
            try
            {
                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                await vm.InsightsAsync();

                // 1. Repeated word: selecting the 2nd "совет" keeps popover anchored to the 2nd occurrence (not 1st!)
                vm.OutputText = "Хороший совет лучше чем плохой совет";
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                var popup = workspace.FindControl<Avalonia.Controls.Primitives.Popup>("WordInsightPopup")!;
                host.UpdateLayout();

                var firstIdx = outputBox.Text!.IndexOf("совет", StringComparison.Ordinal);
                var secondIdx = outputBox.Text!.LastIndexOf("совет", StringComparison.Ordinal);
                Assert.True(secondIdx > firstIdx);

                outputBox.Focus();
                outputBox.SelectionStart = firstIdx;
                outputBox.SelectionEnd = firstIdx + "совет".Length;
                host.UpdateLayout();
                Assert.True(await workspace.TriggerInsightsShortcutAsync());
                host.UpdateLayout();
                var firstAnchorX = workspace.LastPopoverAnchorRect!.Value.X;
                workspace.TryCloseWordInsightPopover();

                outputBox.Focus();
                outputBox.SelectionStart = secondIdx;
                outputBox.SelectionEnd = secondIdx + "совет".Length;
                host.UpdateLayout();
                Assert.True(await workspace.TriggerInsightsShortcutAsync());
                host.UpdateLayout();
                var secondAnchorX = workspace.LastPopoverAnchorRect!.Value.X;
                Assert.True(secondAnchorX > firstAnchorX + 20,
                    $"Expected 2nd occurrence anchor X ({secondAnchorX}) > 1st ({firstAnchorX})");

                // 2. Win+Left (Meta) and AltGr+Left (Ctrl+Alt) must NOT be hijacked by HandlePopoverKeyDown
                Assert.False(workspace.HandlePopoverKeyDown(Key.Left, KeyModifiers.Meta, fromPopoverFocus: true));
                Assert.False(workspace.HandlePopoverKeyDown(Key.Left, KeyModifiers.Control | KeyModifiers.Alt, fromPopoverFocus: true));

                // 3. Dragged popover clamps inside window bounds both on drag and when window shrinks
                workspace.SetPopoverDraggedPosition(new Point(850, 460));
                Assert.True(workspace.PopoverDraggedPosition!.Value.X <= 840);
                host.Width = 520;
                host.Height = 300;
                host.Measure(new Size(520, 300));
                host.Arrange(new Rect(0, 0, 520, 300));
                host.UpdateLayout();
                workspace.HandleHostWindowPositionChanged();
                Assert.True(workspace.PopoverDraggedPosition!.Value.X <= 420);
                Assert.True(workspace.PopoverDraggedPosition!.Value.Y <= 240);

                // 4. Clearing OutputText closes the open popover automatically
                vm.OutputText = "";
                host.UpdateLayout();
                Assert.False(popup.IsOpen);

                // 5. Selection pill reappears after scrolling selection out of view and back into view
                vm.OutputText = "Важный совет\n" + string.Join("\n", Enumerable.Repeat("Дополнительная строка текста.", 60));
                host.UpdateLayout();
                var outputScroll = workspace.FindControl<ScrollViewer>("OutputScroll")!;
                var pill = workspace.FindControl<Button>("OutputSelectionNuancePill")!;
                var wordPos = outputBox.Text!.IndexOf("совет", StringComparison.Ordinal);
                outputBox.Focus();
                outputBox.SelectionStart = wordPos;
                outputBox.SelectionEnd = wordPos + "совет".Length;
                host.UpdateLayout();
                Assert.True(pill.IsVisible);

                outputScroll.Offset = new Vector(0, 320);
                host.UpdateLayout();
                Assert.True(outputScroll.Offset.Y >= 200);
                Assert.False(pill.IsVisible);

                outputScroll.Offset = new Vector(0, 0);
                host.UpdateLayout();
                Assert.True(pill.IsVisible);

                // 6. Selection pill label updates live from uncached to cached when background Insights arrive
                var pillLabel = workspace.FindControl<TextBlock>("OutputSelectionNuanceLabel")!;
                var uncachedPos = outputBox.Text!.IndexOf("Дополнительная", StringComparison.Ordinal);
                outputBox.SelectionStart = uncachedPos;
                outputBox.SelectionEnd = uncachedPos + "Дополнительная".Length;
                host.UpdateLayout();
                Assert.True(pill.IsVisible);
                Assert.Equal(Loc.T("Workspace_SelectionNuancePillText"), pillLabel.Text);

                vm.Insights = [new WordInsight
                {
                    Word = "extra",
                    Current = "Дополнительная",
                    Original = "Дополнительная",
                    Alternatives = [new Alternative { Text = "добавочная" }, new Alternative { Text = "вспомогательная" }],
                }];
                host.UpdateLayout();
                Assert.Equal(Loc.T("Workspace_SelectionNuancePillCachedText", 2), pillLabel.Text);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task WordInsights_SubagentAuditFixes_Matcher_Glossary_Persistence_AndQuickLifecycle()
    {
        // 1. InsightMatcher: Current strictly beats longer Alternative elsewhere; combining marks respected; multi-point agreement diff stays tight
        var quickInsight = new WordInsight
        {
            Word = "quick",
            Current = "quick",
            Original = "quick",
            Alternatives = [new Alternative { Text = "prompt" }, new Alternative { Text = "swift" }],
        };
        Assert.True(InsightMatcher.TryApplyVariant("He made a quick decision, which was a prompt move.", quickInsight, "swift", 0, 0, out var appliedQuick));
        Assert.Equal("He made a swift decision, which was a prompt move.", appliedQuick.UpdatedText);

        Assert.False(InsightMatcher.TryFindBounded("cafe\u0301", "cafe", StringComparison.OrdinalIgnoreCase, out _));
        Assert.True(InsightMatcher.TryFindBounded("cafe latte", "cafe", StringComparison.OrdinalIgnoreCase, out _));

        var clauseBefore = "Этой идеи нам не хватало, она была хороша.";
        var clauseAfter = "Этого замысла нам не хватало, он был хорош.";
        Assert.Equal("замысла", RenderedIn(clauseBefore, clauseAfter, "замысел").Text);

        // Edge punctuation preserved when replacing a selection matched via NormalizePhraseEdgePunctuation
        var punctInsight = new WordInsight { Word = "schnell", Current = "fast", Original = "fast", Alternatives = [new Alternative { Text = "quick" }] };
        Assert.True(InsightMatcher.TryApplyVariant("It is fast.", punctInsight, "quick", 6, 11, out var punctApplied));
        Assert.Equal("It is quick.", punctApplied.UpdatedText);
        Assert.True(InsightMatcher.TryApplyVariant("It is \"Fast\"!", punctInsight, "quick", 6, 13, out var quotedApplied));
        Assert.Equal("It is \"Quick\"!", quotedApplied.UpdatedText);

        // WordInsight.Clone produces deep copy with reset transient UI flags
        var origIns = new WordInsight
        {
            Word = "fast",
            Current = "quick",
            Original = "fast",
            ActiveVariant = "quick",
            Alternatives = [new Alternative { Text = "quick", IsApplying = true, IsKeyboardSelected = true }],
        };
        var clonedIns = origIns.Clone();
        Assert.NotSame(origIns, clonedIns);
        Assert.NotSame(origIns.Alternatives[0], clonedIns.Alternatives[0]);
        Assert.False(clonedIns.Alternatives[0].IsApplying);
        Assert.False(clonedIns.Alternatives[0].IsKeyboardSelected);
        clonedIns.Current = "fast";
        Assert.Equal("quick", origIns.Current);

        // 2. PreservePriorInsightState keeps the currently applied active variant in Alternatives
        var prev = new WordInsight
        {
            Word = "fast",
            Original = "fast",
            Current = "rapid",
            ActiveVariant = "rapid",
            Alternatives = [new Alternative { Text = "rapid" }, new Alternative { Text = "swift" }],
        };
        var incoming = new WordInsight
        {
            Word = "fast",
            Original = "rapid",
            Current = "rapid",
            Alternatives = [new Alternative { Text = "brisk" }],
        };
        var merged = TranslateViewModel.MergeFocusedInsights([prev], [incoming]);
        Assert.Contains(merged[0].Alternatives, a => a.Text == "rapid");
        Assert.True(merged[0].Alternatives.Single(a => a.Text == "rapid").IsActive);

        // 3. HistoryEntry.ExtrasSearchText survives corrupt JSON with null elements
        var corrupt = new HistoryEntry { InsightsJson = "[null,{\"Word\":\"ok\",\"Alternatives\":[null]}]", AlternativesJson = "[null]" };
        Assert.Contains("ok", corrupt.ExtrasSearchText);

        // 4. GlossaryEntry.Matches supports "*" and "auto" scopes
        var starRule = new GlossaryEntry { Source = "deploy", Target = "развернуть", From = "*", To = "ru", Enabled = true };
        Assert.True(starRule.Matches("en", "ru"));

        var dir = Path.Combine(Path.GetTempPath(), "hakata-sa-audit-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            // 5. Case-sensitive Glossary rule "Apple" is NOT overwritten when saving lowercase "apple";
            //    disabled pair-specific rule does NOT block untoggling an active wildcard rule;
            //    source-scoped rule untoggles cleanly under SourceLang="auto"
            settings.Options.Glossary.Add(new GlossaryEntry
            {
                Source = "Apple",
                Kind = GlossaryRuleKind.DoNotTranslate,
                From = "en",
                To = "ru",
                CaseSensitive = true,
                Enabled = true,
            });
            var lowerApple = new WordInsight { Word = "apple", Current = "яблоко", Alternatives = [new Alternative { Text = "яблочко" }] };
            Assert.True(vm.SaveInsightToGlossary(lowerApple, lowerApple.Alternatives[0]));
            Assert.Contains(settings.Options.Glossary, g => g.Source == "Apple" && g.Kind == GlossaryRuleKind.DoNotTranslate);
            Assert.Contains(settings.Options.Glossary, g => g.Source == "apple" && g.Target == "яблочко");

            settings.Options.Glossary.Add(new GlossaryEntry
            {
                Source = "deploy",
                Target = "old",
                From = "en",
                To = "ru",
                Enabled = false,
            });
            settings.Options.Glossary.Add(new GlossaryEntry
            {
                Source = "deploy",
                Target = "развернуть",
                From = "",
                To = "ru",
                Enabled = true,
            });
            var deployInsight = new WordInsight { Word = "deploy", Alternatives = [new Alternative { Text = "развернуть" }] };
            Assert.True(vm.SaveInsightToGlossary(deployInsight, deployInsight.Alternatives[0]));
            Assert.DoesNotContain(settings.Options.Glossary, g => g.Source == "deploy" && g.Enabled);

            settings.Options.Glossary.Add(new GlossaryEntry
            {
                Source = "kernel",
                Target = "ядро",
                From = "en",
                To = "ru",
                Enabled = true,
            });
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "auto");
            var kernelInsight = new WordInsight { Word = "kernel", Alternatives = [new Alternative { Text = "ядро" }] };
            Assert.True(vm.SaveInsightToGlossary(kernelInsight, kernelInsight.Alternatives[0]));
            Assert.DoesNotContain(settings.Options.Glossary, g => g.Source == "kernel");
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");

            // 6. Restoring 2 focused phrase lookups does NOT misclassify as full scan
            vm.InputText = "Important advice";
            await vm.TranslateAsync();
            await vm.InsightsForPhraseAsync("Important", fromOutput: false, openCard: false);
            await vm.InsightsForPhraseAsync("advice", fromOutput: false, openCard: false);
            Assert.Equal(2, vm.Insights.Count);
            var entryA = vm.History.Current!;
            var entryB = new HistoryEntry { Source = "Other", Output = "Другое", From = "en", To = "ru" };
            history.Add(entryB);
            vm.History.SelectedEntry = entryB;
            vm.History.SelectedEntry = entryA;
            var callsBeforeFull = stub.InsightsCalls;
            await vm.InsightsAsync();
            Assert.True(stub.InsightsCalls > callsBeforeFull, "2 focused lookups must still allow a full scan after restore");

            // 7. Quick Translate: toggling UseSmartInsightApply preserves lastEntry & syncs Main VM;
            //    Esc closes QuickInsightsStrip before closing window; PromoteInsightToTop ignores detached items
            using var qvm = new QuickTranslateViewModel(svc, coordinator, history);
            qvm.SourceText = "Important advice";
            Assert.True(await qvm.TranslateAsync());
            await qvm.InsightsAsync();
            Assert.True(qvm.InsightsVisible);

            var closed = false;
            qvm.CloseRequested += (_, _) => closed = true;
            qvm.CancelCommand.Execute(null); // 1st Esc closes strip, not popup
            Assert.False(qvm.InsightsVisible);
            Assert.False(closed);
            qvm.CancelCommand.Execute(null); // 2nd Esc closes popup
            Assert.True(closed);

            // Reopen & toggle Smart AI <-> Instant: must NOT wipe lastEntry (OpenInMain still gets matching entry)
            qvm.InsightsVisible = true;
            qvm.UseSmartInsightApply = true;
            Assert.True(vm.UseSmartInsightApply); // Main VM synced via SettingsService.Saved
            HistoryEntry? handedEntry = null;
            qvm.OpenInMainRequested += (_, _, _, e) => handedEntry = e;
            qvm.OpenInMainCommand.Execute(null);
            Assert.NotNull(handedEntry);

            // Detached insight is NOT duplicated into qvm.Insights by PromoteInsightToTop
            var detached = new WordInsight { Word = "ghost" };
            var countBefore = qvm.Insights.Count;
            qvm.PromoteInsightToTop(detached);
            Assert.Equal(countBefore, qvm.Insights.Count);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public async Task WordInsights_SubagentAuditFixes_LocateSelection_StaleGuard_AndFocusedVariantEnter()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-sa-ui-" + Guid.NewGuid().ToString("n"));
        try
        {
            var stub = new InsightsTestProvider();
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "en",
                TargetLang = "ru",
                InsightsApplyMode = InsightApplyMode.InstantLocal,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
            };
            var history = new History(dir);
            var svc = new SettingsService(settings);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(svc, history, coordinator, stub, stub, new MicrophoneRecorder(), new FakePlayer());

            var workspace = new Views.Main.TranslationWorkspace { DataContext = vm };
            var host = new Window { Width = 960, Height = 520, Content = workspace };
            host.Show();
            try
            {
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                var popup = workspace.FindControl<Avalonia.Controls.Primitives.Popup>("WordInsightPopup")!;
                Assert.False(ToolTip.GetServiceEnabled(outputBox));

                vm.InputText = "Important advice";
                await vm.TranslateAsync();
                await vm.InsightsAsync();
                host.UpdateLayout();

                // 1. InspectInsightInPopover refuses to open when IsStale == true
                vm.InputText = "Important advice edited";
                Assert.True(vm.IsStale);
                workspace.InspectInsightInPopover(vm.Insights[0]);
                Assert.False(popup.IsOpen);

                // Restore non-stale state
                vm.InputText = "Important advice";
                Assert.False(vm.IsStale);

                // 2. Tabbing to variant #2 and pressing Enter applies variant #2 (not variant #1)
                var multiInsight = new WordInsight
                {
                    Word = "advice",
                    Current = "совет",
                    Original = "совет",
                    Alternatives =
                    [
                        new Alternative { Text = "рекомендация", Explanation = "v1" },
                        new Alternative { Text = "подсказка", Explanation = "v2" },
                    ],
                };
                vm.Insights = [multiInsight];
                workspace.InspectInsightInPopover(multiInsight);
                host.UpdateLayout();
                Assert.True(popup.IsOpen);

                var fakeVariant2Btn = new Button { DataContext = multiInsight.Alternatives[1] };
                fakeVariant2Btn.Classes.Add("insightVariantApply");
                Assert.True(workspace.HandlePopoverKeyDown(Key.Enter, KeyModifiers.None, fromPopoverFocus: true, source: fakeVariant2Btn));
                await Task.Delay(50);
                Assert.Contains("подсказка", vm.OutputText);
                Assert.DoesNotContain("рекомендация", vm.OutputText);

                // 3. Locate in output highlights the word instead of collapsing selection to 0 length
                var locateOutputBtn = new Button { DataContext = multiInsight };
                var method = typeof(Views.Main.TranslationWorkspace).GetMethod(
                    "OnLocateInsightInOutput",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                method.Invoke(workspace, [locateOutputBtn, new Avalonia.Interactivity.RoutedEventArgs()]);
                host.UpdateLayout();
                Assert.NotEqual(outputBox.SelectionStart, outputBox.SelectionEnd);
                var selStart = Math.Min(outputBox.SelectionStart, outputBox.SelectionEnd);
                var selEnd = Math.Max(outputBox.SelectionStart, outputBox.SelectionEnd);
                Assert.Equal("подсказка", outputBox.Text![selStart..selEnd]);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    sealed class DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }

    sealed class FakeKeyboardHost(Func<Task<bool>> onInsights) : TranslateViewModel.IKeyboardHost
    {
        public void FocusInput() { }
        public Task OpenSettingsAsync() => Task.CompletedTask;
        public Task<string?> GetClipboardTextAsync() => Task.FromResult<string?>(null);
        public Task<bool> SetClipboardTextAsync(string text) => Task.FromResult(true);
        public Task<bool> TriggerInsightsShortcutAsync() => onInsights();
    }

    sealed class InsightsTestProvider : ITranslationProvider, ISpeechProvider, IModelCatalog
    {
        public int InsightsCalls;
        public int ApplyCalls;
        public InsightRequestOptions? LastOptions;
        public ProviderRoute? LastRouteOverride;
        public Func<CancellationToken, Task<List<WordInsight>>>? InsightsGate;
        public Func<CancellationToken, Task<string>>? ApplyGate;

        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(10, 5, false));
            yield return "Важный совет";
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", new List<Alternative>()));

        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            InsightsWithOptionsAsync(text, translation, from, to, new InsightRequestOptions(), null, ct, onUsage);

        public Task<List<WordInsight>> InsightsWithOptionsAsync(string text, string translation, string from, string to,
            InsightRequestOptions options, ProviderRoute? routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            InsightsCalls++;
            LastOptions = options;
            LastRouteOverride = routeOverride;
            onUsage?.Invoke(new TokenUsage(12, 8, false));

            if (InsightsGate is { } gate)
                return gate(ct);

            if (options.Steering == InsightSteering.Formal)
            {
                return Task.FromResult(new List<WordInsight>
                {
                    new()
                    {
                        Word = "Important",
                        Current = "Важный",
                        Original = "Важный",
                        Kind = "Тон",
                        Alternatives = [new Alternative { Text = "значимый", Explanation = "более официально" }],
                    },
                });
            }

            if (!string.IsNullOrWhiteSpace(options.FocusPhrase) &&
                options.FocusPhrase.Contains("Important", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new List<WordInsight>
                {
                    new()
                    {
                        Word = "Important",
                        Current = "Важный",
                        Original = "Важный",
                        Kind = "Точность",
                        Alternatives = [new Alternative { Text = "ценный", Explanation = "подчёркивает пользу" }],
                    },
                });
            }

            return Task.FromResult(new List<WordInsight>
            {
                new()
                {
                    Word = "advice",
                    Current = "совет",
                    Original = "совет",
                    Kind = "Тон",
                    Note = "Степень формальности",
                    Alternatives = [new Alternative { Text = "рекомендация", Explanation = "официальнее" }],
                },
            });
        }

        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            ApplyCalls++;
            onUsage?.Invoke(new TokenUsage(10, 6, false));
            if (ApplyGate is { } gate)
                return gate(ct);
            return Task.FromResult("Значимый совет");
        }

        public Task<(string Source, string Translation)> TransliterationAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", ""));

        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("");

        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("");

        public Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct) =>
            Task.FromResult((Array.Empty<byte>(), "audio/mpeg", 0d));

        public Task<List<ModelListing>> ListModelCatalogAsync(ProviderRoute route, CancellationToken ct = default) =>
            Task.FromResult(new List<ModelListing>());
    }

    /// <summary>BUG-15: QuickTranslateViewModel.ApplyInsightVariantAsync error populates StatusDetail and StatusSettingsTab.</summary>
    [Fact]
    public Task Quick_ApplyInsightVariant_ErrorPopulatesStatusDetailAndSettingsTab() => WithTempHomeAsync(async _ =>
    {
        var stub = new InsightsTestProvider
        {
            ApplyGate = _ => Task.FromException<string>(
                new HttpRequestException("apply insight unauthorized", null, HttpStatusCode.Unauthorized)),
        };
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            SaveExtras = true,
            SourceLang = "en",
            TargetLang = "ru",
            InsightsApplyMode = InsightApplyMode.SmartAi,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
        };
        var history = new History();
        var svc = new SettingsService(settings);
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var qvm = new QuickTranslateViewModel(svc, coordinator, history);

        qvm.SourceText = "Important advice";
        Assert.True(await qvm.TranslateAsync());
        await qvm.InsightsAsync();
        Assert.NotEmpty(qvm.Insights);

        var applied = await qvm.ApplyInsightVariantAsync(qvm.Insights[0], "рекомендация", useAiOverride: true);
        Assert.False(applied);
        Assert.True(qvm.IsError);
        Assert.Contains("unauthorized", qvm.StatusDetail ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ProviderErrors.ProvidersTab, qvm.StatusSettingsTab);
    });

    /// <summary>BUG-17: QuickTranslateViewModel.RevertInsightWordAsync preserves sentence-cased result.AppliedText in insight.Current and persisted History.</summary>
    [Fact]
    public Task Quick_RevertInsightWord_PreservesAppliedCasingConsistentWithHistory() => WithTempHomeAsync(async _ =>
    {
        var stub = new InsightsTestProvider();
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            SaveExtras = true,
            SourceLang = "en",
            TargetLang = "ru",
            InsightsApplyMode = InsightApplyMode.InstantLocal,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
        };
        var history = new History();
        var svc = new SettingsService(settings);
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var qvm = new QuickTranslateViewModel(svc, coordinator, history);

        qvm.SourceText = "Important advice";
        Assert.True(await qvm.TranslateAsync());
        Assert.Equal("Важный совет", qvm.OutputText);

        var insight = new WordInsight
        {
            Word = "Important",
            Original = "важный", // lowercase metadata while sentence-start output uses "Важный"
            Current = "Важный",
            Alternatives = [new Alternative { Text = "значимый", Explanation = "v1" }],
        };
        qvm.Insights = [insight];

        Assert.True(await qvm.ApplyInsightVariantAsync(insight, "значимый", useAiOverride: false));
        Assert.StartsWith("Значимый", qvm.OutputText);
        Assert.True(insight.CanRevertWord);

        Assert.True(await qvm.RevertInsightWordAsync(insight, useAiOverride: false));
        Assert.Equal("Важный совет", qvm.OutputText);
        Assert.Equal("Важный", insight.Current);
        Assert.Equal("Важный", history.Entries[0].Insights[0].Current);
        Assert.Equal("Важный совет", history.Entries[0].Output);
    });
}
