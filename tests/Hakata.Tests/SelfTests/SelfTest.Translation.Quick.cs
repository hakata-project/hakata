using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    /// <summary>The alternatives count is a setting: it is clamped to 1..5, defaults to 3, and the
    /// real provider sends it into the prompt of every alternatives request.</summary>
    [Fact]
    public async Task AlternativesCountFlows()
    {
        Assert.True(new TranslationOptions().AlternativesCount == 3, "alternatives count: a fresh options default is 3");
        var clamped = new TranslationOptions();
        clamped.AlternativesCount = 99;
        Assert.True(clamped.AlternativesCount == 5, "alternatives count: 99 clamps to 5");
        clamped.AlternativesCount = 0;
        Assert.True(clamped.AlternativesCount == 1, "alternatives count: 0 clamps to 1");
        Assert.True(Prompts.AlternativesSystem("en", "de", 3).Contains("exactly 3"),
            "alternatives count: the default prompt still says exactly 3");

        var (listener, baseUrl, bodies) = await StartMock(
            "{\"original_description\":\"d1\",\"alternatives\":[]}",
            "{\"original_description\":\"d2\",\"alternatives\":[]}");
        try
        {
            var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = baseUrl, Model = "mock" }] };
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);

            settings.Options.AlternativesCount = 5;
            await provider.AlternativesAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken);
            Assert.True(bodies.Count == 1 && bodies[0].Contains("exactly 5") && !bodies[0].Contains("exactly 3"),
                "alternatives count: the setting reaches the request prompt");

            settings.Options.AlternativesCount = 3;
            await provider.AlternativesAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken);
            Assert.True(bodies.Count == 2 && bodies[1].Contains("exactly 3"),
                "alternatives count: back at the default the prompt says exactly 3 again");

            // the field lives in the settings dialog: its Save is the write path that lands the value
            var dialog = new SettingsViewModel(new SettingsService(settings), http) { AlternativesCount = 4 };
            dialog.SaveCommand.Execute(null);
            Assert.True(settings.Options.AlternativesCount == 4,
                "alternatives count: the settings dialog saves the field");
            dialog.AlternativesCount = 9; // the model clamps, so 9 lands as 5
            dialog.SaveCommand.Execute(null);
            Assert.True(settings.Options.AlternativesCount == 5,
                "alternatives count: the dialog's value is clamped on save");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task InsightsErrorSetsPanelStateAndResetsOnClose()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            var history = new History(dir);
            using var http = new HttpClient(new FailingHttpHandler(HttpStatusCode.InternalServerError, "insights boom"));
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            vm.OutputText = "bonjour";
            vm.IsStale = false;

            await vm.InsightsAsync();

            Assert.True(vm.InsightsVisible);
            Assert.True(vm.InsightsFailed);
            Assert.False(string.IsNullOrEmpty(vm.InsightsDescription));
            Assert.Equal("Word insights failed", vm.Status);
            Assert.True(vm.IsError);
            Assert.False(vm.IsExtraBusy);
            Assert.False(vm.ShowProgress);

            vm.CloseInsightsCommand.Execute(null);
            Assert.False(vm.InsightsVisible);
            Assert.False(vm.InsightsFailed);
            Assert.Equal("", vm.InsightsDescription);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AlternativesFailureSetsStatusDetail()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            var history = new History(dir);
            using var http = new HttpClient(new FailingHttpHandler(HttpStatusCode.InternalServerError, "alternatives boom"));
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            vm.OutputText = "bonjour";
            vm.IsStale = false;

            await vm.AlternativesAsync();

            Assert.True(vm.AlternativesFailed);
            Assert.Equal("Alternatives failed", vm.Status);
            Assert.True(vm.IsError);
            Assert.False(string.IsNullOrEmpty(vm.StatusDetail));
            Assert.Equal(vm.StatusDetail, vm.StatusTip);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HasOutputTracksOutputText()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings();
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.False(vm.HasOutput);
            vm.OutputText = "bonjour";
            Assert.True(vm.HasOutput);
            Assert.Contains(nameof(TranslateViewModel.HasOutput), changed);

            changed.Clear();
            vm.OutputText = "";
            Assert.False(vm.HasOutput);
            Assert.Contains(nameof(TranslateViewModel.HasOutput), changed);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CopyTextPreservesAndRestoresErrorStatus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings();
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.Status = "Translation failed";
            vm.IsError = true;
            vm.StatusDetail = "raw 500 error";
            vm.StatusSettingsTab = 0;

            await vm.CopyTextAsync("bonjour");

            Assert.Equal("Copied", vm.Status);
            Assert.False(vm.IsError);
            Assert.Null(vm.StatusDetail);
            Assert.Null(vm.StatusSettingsTab);

            await Task.Delay(2250, TestContext.Current.CancellationToken);

            Assert.Equal("Translation failed", vm.Status);
            Assert.True(vm.IsError);
            Assert.Equal("raw 500 error", vm.StatusDetail);
            Assert.Equal(0, vm.StatusSettingsTab);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GlossaryPromptsAndMatching()
    {
        var options = new TranslationOptions
        {
            Glossary =
            [
                new GlossaryEntry { Source = "API key", Target = "ключ API", Kind = GlossaryRuleKind.TranslateAs, From = "en", To = "ru" },
                new GlossaryEntry { Source = "Hakata", Kind = GlossaryRuleKind.DoNotTranslate, CaseSensitive = true },
                new GlossaryEntry { Source = "disabled", Target = "выключено", Enabled = false },
                new GlossaryEntry { Source = "germanOnly", Target = "nurDeutsch", From = "en", To = "de" },
                new GlossaryEntry { Source = "missingTarget", Target = "", Kind = GlossaryRuleKind.TranslateAs },
            ],
        };

        Assert.True(options.Glossary[0].Matches("en", "ru"));
        Assert.True(options.Glossary[0].Matches("auto", "ru"));
        Assert.False(options.Glossary[0].Matches("fr", "ru"));
        Assert.False(options.Glossary[0].Matches("en", "de"));
        Assert.True(options.Glossary[1].Matches("ja", "en"));
        Assert.False(options.Glossary[2].Matches("en", "ru"));
        Assert.False(options.Glossary[4].Matches("en", "ru"));

        var prompt = Prompts.TranslateSystem("en", "ru", options, QualityTier.Standard);
        Assert.Contains("translate \"API key\" as \"ключ API\" (match case-insensitively)", prompt);
        Assert.Contains("keep \"Hakata\" untranslated (match exact case)", prompt);
        Assert.DoesNotContain("disabled", prompt);
        Assert.DoesNotContain("germanOnly", prompt);
        Assert.DoesNotContain("missingTarget", prompt);

        var autoPrompt = Prompts.TranslateSystem("auto", "ru", options, QualityTier.Standard);
        Assert.Contains("translate \"API key\" as \"ключ API\"", autoPrompt);
        Assert.Contains("keep \"Hakata\" untranslated", autoPrompt);
    }

    [Fact]
    public void PostEditOutputPersistsToHistoryAndClearDoesNotEraseIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);

            vm.History.SelectedEntry = entry;
            Assert.Equal("hallo", vm.OutputText);

            vm.OutputText = "hallo, Welt!";
            vm.CommitOutputEdit();
            Assert.Equal("hallo, Welt!", entry.Output);

            vm.ClearInputCommand.Execute(null);
            Assert.Equal("", vm.OutputText);
            Assert.Equal("hallo, Welt!", entry.Output);

            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Single(reloaded.Entries);
            Assert.Equal("hallo, Welt!", reloaded.Entries[0].Output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ApplyAlternativeReplacesOutputAndPersists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);
            vm.History.SelectedEntry = entry;

            Assert.False(vm.ApplyAlternative(""));
            Assert.True(vm.ApplyAlternative("Guten Tag"));
            Assert.Equal("Guten Tag", vm.OutputText);
            Assert.Equal("Guten Tag", entry.Output);
            Assert.Equal("Applied alternative", vm.Status);

            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Equal("Guten Tag", reloaded.Entries[0].Output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ApplyInsightVariantSubstitutesSelectionSiblingOrCursor()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "That is a fast way", Output = "Das ist ein schneller Weg", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);
            vm.History.SelectedEntry = entry;

            var insight = new WordInsight
            {
                Word = "fast",
                Kind = "Speed",
                Alternatives =
                [
                    new Alternative { Text = "schneller" },
                    new Alternative { Text = "rascher" },
                    new Alternative { Text = "flink" },
                ],
            };

            // 1. Replace explicit selection ("schneller" at [12..21])
            var caret1 = vm.ApplyInsightVariant(insight, "rascher", 12, 21);
            Assert.Equal(19, caret1);
            Assert.Equal("Das ist ein rascher Weg", vm.OutputText);
            Assert.Equal("Replaced selection", vm.Status);

            // 2. No selection: replace sibling variant ("rascher" -> "flink")
            var caret2 = vm.ApplyInsightVariant(insight, "flink", 0, 0);
            Assert.Equal(17, caret2);
            Assert.Equal("Das ist ein flink Weg", vm.OutputText);
            Assert.Equal("Replaced variant", vm.Status);

            // 3. Word-boundary guard & no blind append at cursor when no match exists
            vm.OutputText = "information";
            var shortInsight = new WordInsight
            {
                Word = "at",
                Alternatives = [new Alternative { Text = "in" }, new Alternative { Text = "on" }],
            };
            var caret3 = vm.ApplyInsightVariant(shortInsight, "on", 0, 0);
            Assert.Equal(-1, caret3);
            Assert.Equal("information", vm.OutputText);
            Assert.Equal("Select the phrase to replace, then click Apply", vm.Status);

            // 4. Match via WordInsight.Current even when Current is not in Alternatives
            vm.OutputText = "Das ist ein prompter Weg";
            var currentInsight = new WordInsight
            {
                Word = "fast",
                Current = "prompter",
                Alternatives = [new Alternative { Text = "flink" }],
            };
            var caret4 = vm.ApplyInsightVariant(currentInsight, "flink", 0, 0);
            Assert.Equal(17, caret4);
            Assert.Equal("Das ist ein flink Weg", vm.OutputText);
            Assert.Equal("Replaced variant", vm.Status);
            Assert.Equal("Das ist ein flink Weg", entry.Output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RevertOutputRestoresOriginalTranslation()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", OriginalOutput = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);

            vm.History.SelectedEntry = entry;
            Assert.False(vm.CanRevertOutput);

            Assert.True(vm.ApplyAlternative("Guten Tag"));
            Assert.True(vm.CanRevertOutput);
            Assert.Equal("Guten Tag", vm.OutputText);

            vm.RevertOutputCommand.Execute(null);
            Assert.False(vm.CanRevertOutput);
            Assert.Equal("hallo", vm.OutputText);
            Assert.Equal("hallo", entry.Output);
            Assert.Equal("Reverted to original translation", vm.Status);

            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Equal("hallo", reloaded.Entries[0].Output);
            Assert.Equal("hallo", reloaded.Entries[0].OriginalOutput);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplyInsightVariantAsyncRewritesViaProviderAndPreservesOriginal()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                "{\"choices\":[{\"message\":{\"content\":\"{\\\"translation\\\":\\\"Это стремительный способ решить задачу\\\"}\"}}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":8}}"));
            ctx.Response.Close();
        }, "apply insight: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "en", TargetLang = "ru",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry
            {
                Source = "This is a fast way to solve the problem",
                Output = "Это быстрый способ решить задачу",
                OriginalOutput = "Это быстрый способ решить задачу",
                From = "en",
                To = "ru",
            };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);
            vm.History.SelectedEntry = entry;

            var insight = new WordInsight
            {
                Word = "fast",
                Current = "быстрый",
                Alternatives = [new Alternative { Text = "стремительный" }],
            };

            Assert.True(await vm.ApplyInsightVariantAsync(insight, "стремительный"));
            Assert.Equal("Это стремительный способ решить задачу", vm.OutputText);
            Assert.Equal("Это стремительный способ решить задачу", entry.Output);
            Assert.Equal("Это быстрый способ решить задачу", entry.OriginalOutput);
            Assert.True(vm.CanRevertOutput);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TextDiffComputesWordAndCjkDiffs()
    {
        Assert.Empty(TextDiff.Compute("", ""));

        var same = TextDiff.Compute("Hello world", "Hello world");
        Assert.Single(same);
        Assert.Equal(DiffKind.Unchanged, same[0].Kind);
        Assert.False(TextDiff.HasChanges(same));

        var wordDiff = TextDiff.Compute("The quick brown fox", "The fast brown dog");
        Assert.True(TextDiff.HasChanges(wordDiff));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Removed && s.Text.Contains("quick"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Added && s.Text.Contains("fast"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Removed && s.Text.Contains("fox"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Added && s.Text.Contains("dog"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Unchanged && s.Text.Contains("brown"));

        var cjkDiff = TextDiff.Compute("東京駅に行く", "新宿駅に行く");
        Assert.Contains(cjkDiff, s => s.Kind == DiffKind.Removed && s.Text == "東京");
        Assert.Contains(cjkDiff, s => s.Kind == DiffKind.Added && s.Text == "新宿");
        Assert.Contains(cjkDiff, s => s.Kind == DiffKind.Unchanged && s.Text == "駅に行く");
    }

    [Fact]
    public async Task BackTranslateAsyncFetchesBilledResultAndHandlesErrorsAndClose()
    {
        var prefix = LocalPrefix();
        var fail = false;
        using var listener = StartMock(prefix, async ctx =>
        {
            if (fail)
            {
                ctx.Response.StatusCode = 500;
                await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"boom\"}}"));
                ctx.Response.Close();
                return;
            }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                "{\"choices\":[{\"message\":{\"content\":\"{\\\"back_translation\\\":\\\"Hello, world!\\\"}\"}}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":6}}"));
            ctx.Response.Close();
        }, "back-translate: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "en", TargetLang = "de",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "Hello world", Output = "Hallo Welt", OriginalOutput = "Hallo Welt", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);
            vm.History.SelectedEntry = entry;

            await vm.BackTranslateAsync();
            Assert.True(vm.BackTranslationVisible);
            Assert.False(vm.BackTranslationFailed);
            Assert.Equal("Hello, world!", vm.BackTranslationText);
            Assert.Equal("Back-translation ready", vm.Status);
            Assert.Equal(12, entry.PromptTokens);
            Assert.Equal(6, entry.CompletionTokens);

            // Applying an alternative clears the outdated back-translation
            Assert.True(vm.ApplyAlternative("Servus Welt"));
            Assert.False(vm.BackTranslationVisible);
            Assert.Equal("", vm.BackTranslationText);

            // Error path sets BackTranslationFailed and IsError
            fail = true;
            await vm.BackTranslateAsync();
            Assert.True(vm.BackTranslationVisible);
            Assert.True(vm.BackTranslationFailed);
            Assert.True(vm.IsError);
            Assert.Equal("Back-translation failed", vm.Status);

            vm.CloseBackTranslationCommand.Execute(null);
            Assert.False(vm.BackTranslationVisible);
            Assert.False(vm.BackTranslationFailed);
            Assert.Equal("", vm.BackTranslationText);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VersionDiffTracksOriginalVsEditedOutput()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", OriginalOutput = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);
            vm.History.SelectedEntry = entry;

            Assert.False(vm.CanRevertOutput);
            Assert.False(vm.ToggleVersionDiffCommand.CanExecute(null));
            Assert.False(vm.VersionDiffVisible);

            Assert.True(vm.ApplyAlternative("Guten Tag"));
            Assert.True(vm.CanRevertOutput);
            Assert.True(vm.ToggleVersionDiffCommand.CanExecute(null));
            Assert.Equal("hallo", vm.OriginalOutputText);

            vm.ToggleVersionDiffCommand.Execute(null);
            Assert.True(vm.VersionDiffVisible);

            vm.RevertOutputCommand.Execute(null);
            Assert.False(vm.CanRevertOutput);
            Assert.False(vm.VersionDiffVisible);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AutoDetectedSourceLanguageIsSavedOnHistoryEntryAndRestored()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            ctx.Response.ContentType = "application/json";
            if (body.Contains("Identify the language"))
            {
                await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                    "{\"choices\":[{\"message\":{\"content\":\"{\\\"iso\\\":\\\"ja\\\",\\\"label\\\":\\\"Japanese\\\",\\\"is_mixed\\\":false}\"}}]}"));
                ctx.Response.Close();
                return;
            }
            await WriteSse(ctx,
                "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\n",
                "data: [DONE]\n\n");
        }, "auto-detect history: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "auto", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var other = new HistoryEntry { Source = "Hallo", Output = "Hello", OriginalOutput = "Hello", From = "de", To = "en" };
            history.Add(other);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);

            vm.InputText = "こんにちは";
            await vm.TranslateAsync();

            var created = vm.History.Current;
            Assert.NotNull(created);
            Assert.Equal("ja", created!.From);
            Assert.Equal("en", created.To);
            Assert.Equal("auto", settings.SourceLang);

            // Switch to another history entry, then back to the auto-detected one
            vm.History.SelectedEntry = other;
            Assert.Equal("de", vm.SourceSelected?.Iso);
            Assert.Equal("German", vm.SourceText);

            vm.History.SelectedEntry = created;
            Assert.Equal("ja", vm.SourceSelected?.Iso);
            Assert.Equal("Japanese", vm.SourceText);
            Assert.Equal("en", vm.TargetSelected?.Iso);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClearInput_ResetsHistoryCurrentAndRejectsLateTransliteration()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
                SourceLang = "en",
                TargetLang = "ja",
                Transliteration = true,
                TransliterationOnSource = true,
            };
            var history = new History(dir);
            var translitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var translitRelease = new TaskCompletionSource<(string Source, string Target)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new DelayedExtraProvider(translitStarted, translitRelease);
            using var coordinator = new TranslationCoordinator(provider, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "Hello";
            await vm.TranslateAsync();
            await translitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.NotNull(vm.History.Current);
            vm.OutputText = "Edited";
            Assert.True(vm.CanRevertOutput);

            vm.ClearInputCommand.Execute(null);
            Assert.Null(vm.History.Current);
            Assert.False(vm.CanRevertOutput);
            Assert.Equal("", vm.OriginalOutputText);
            Assert.Equal("", vm.OutputText);

            translitRelease.SetResult(("haro", "konnichiwa"));
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Equal("", vm.TranslitSource);
            Assert.Equal("", vm.TranslitTarget);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AlternativesCancelViaEscapeAndNullEntryVariantGuardAndHistoryDeleteRevertState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
                SourceLang = "en",
                TargetLang = "de",
            };
            var history = new History(dir);
            var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new DelayedExtraProvider(null, null, applyStarted, applyRelease);
            using var coordinator = new TranslationCoordinator(provider, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            // 1. AlternativesAsync cancelled by Escape while IsExtraBusy hides the panel and clears description.
            vm.InputText = "Hello";
            await vm.TranslateAsync();
            var altTask = vm.AlternativesAsync();
            await Task.Delay(30, TestContext.Current.CancellationToken);
            Assert.True(vm.IsExtraBusy);
            Assert.True(vm.AlternativesVisible);
            var escHandled = await vm.HandleShortcutAsync(ShortcutKey.Escape, ctrl: false, shift: false);
            Assert.True(escHandled);
            await altTask;
            Assert.False(vm.AlternativesVisible);
            Assert.Equal("", vm.AlternativesDescription);

            // 2. ApplyInsightVariantAsync started with History.Current == null does not overwrite a newly selected entry.
            var savedEntry = vm.History.Current!;
            vm.ClearInputCommand.Execute(null);
            vm.InputText = "Hello";
            vm.OutputText = "Hallo";
            Assert.Null(vm.History.Current);
            var applyTask = vm.ApplyInsightVariantAsync(new WordInsight { Word = "Hallo", Current = "Hallo" }, "Hi");
            await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            vm.History.SelectedEntry = savedEntry;
            var expectedSavedOutput = savedEntry.Output;
            applyRelease.SetResult("Hi");
            var applied = await applyTask;
            Assert.False(applied);
            Assert.Equal(expectedSavedOutput, savedEntry.Output);
            Assert.Equal(expectedSavedOutput, vm.OutputText);

            // 3. Deleting the current history entry clears Revert / Version Diff state.
            vm.OutputText = "Modified";
            Assert.True(vm.CanRevertOutput);
            vm.History.DeleteSelectedCommand.Execute(null);
            vm.History.DeleteSelectedCommand.Execute(null);
            Assert.Null(vm.History.Current);
            Assert.False(vm.CanRevertOutput);
            Assert.Equal("", vm.OriginalOutputText);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PresetsReloadDoesNotMarkStaleWhenContextUnchanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var preset = new TranslationPreset { Id = "p1", Name = "Legal", Context = "contract" };
            var settings = new AppSettings();
            settings.Options.Presets.Add(preset);
            settings.Options.Preset = preset.Id;

            var history = new History(dir);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);

            vm.InputText = "hello";
            vm.OutputText = "hallo";
            vm.IsStale = false;

            // Simulates closing Settings without editing the active preset's context
            vm.Presets.Reload();
            Assert.False(vm.IsStale);

            // Editing the active preset's context in Settings and reloading marks the output stale
            preset.Context = "medical";
            vm.Presets.Reload();
            Assert.True(vm.IsStale);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class DelayedExtraProvider(
        TaskCompletionSource? translitStarted = null,
        TaskCompletionSource<(string Source, string Target)>? translitRelease = null,
        TaskCompletionSource? applyStarted = null,
        TaskCompletionSource<string>? applyRelease = null) : StubTranslationProvider
    {
        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return "こんにちは";
            onCut?.Invoke(false);
        }

        public override async Task<(string Source, string Translation)> TransliterationAsync(string text, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            translitStarted?.TrySetResult();
            if (translitRelease is not null)
                return await translitRelease.Task.WaitAsync(ct);
            return ("", "");
        }

        public override async Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ("", []);
        }

        public override async Task<string> ApplyInsightAsync(string source, string existingTranslation, string word,
            string currentVariant, string chosenVariant, string from, string to, CancellationToken ct,
            Action<TokenUsage>? onUsage = null)
        {
            applyStarted?.TrySetResult();
            if (applyRelease is not null)
                return await applyRelease.Task.WaitAsync(ct);
            return chosenVariant;
        }
    }

    sealed class ScriptedQuickProvider(Func<int, IAsyncEnumerable<string>> onTranslate) : StubTranslationProvider
    {
        int calls;
        public override IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
            onTranslate(++calls);
    }

    [Fact]
    public async Task QuickTranslateClearsOutputOnSameLanguageAndApplyFallbackAvoidsRetranslate()
    {
        static async IAsyncEnumerable<string> YieldOnce(string text)
        {
            await Task.Yield();
            yield return text;
        }
        static async IAsyncEnumerable<string> ThrowFailure(Exception ex)
        {
            await Task.Yield();
            throw ex;
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            SourceLang = "en",
            TargetLang = "ja",
            Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
        };
        var service = new SettingsService(settings);
        var provider = new ScriptedQuickProvider(call => call switch
        {
            1 => YieldOnce("こんにちは"),
            2 => ThrowFailure(new HttpRequestException("provider error")),
            3 => YieldOnce("Hallo"),
            _ => ThrowFailure(new SameLanguageException("de")),
        });
        using var coordinator = new TranslationCoordinator(provider, settings, new History());
        using var vm = new QuickTranslateViewModel(service, coordinator) { AutoRetranslateDelayMs = 20 };

        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ja");
        vm.SourceText = "Hello";
        await vm.TranslateCommand.ExecuteAsync(null);
        Assert.Equal("こんにちは", vm.OutputText);

        // Switching target language triggers a re-translate on call #2 (provider error) which must clear
        // prior Japanese output so stale wrong-language output cannot remain active with IsOutputStale == false.
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "de");
        for (var i = 0; i < 50 && (vm.IsBusy || !vm.IsError); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await coordinator.UntilIdleAsync();
        Assert.True(vm.IsError);
        Assert.Equal("", vm.OutputText);
        Assert.False(vm.HasOutput);
        Assert.False(vm.IsOutputStale);

        // Succeed into German (call #3), then hit SameLanguageException (call #4) -> prior output must also be cleared.
        await vm.TranslateCommand.ExecuteAsync(null);
        Assert.Equal("Hallo", vm.OutputText);
        await vm.TranslateCommand.ExecuteAsync(null);
        Assert.Equal("", vm.OutputText);
        Assert.False(vm.HasOutput);
        Assert.False(vm.IsOutputStale);

        // ApplyFallbackFrom must copy error details and suppress auto-retranslate even on a different source.
        using var fallbackSource = new QuickTranslateViewModel(service, coordinator) { AutoRetranslateDelayMs = 0 };
        fallbackSource.SourceText = "New text";
        fallbackSource.OutputText = "Neuer Text";
        fallbackSource.Status = "Paste failed";
        fallbackSource.StatusDetail = "Raw error detail";
        fallbackSource.StatusSettingsTab = ProviderErrors.ProvidersTab;
        fallbackSource.IsError = true;

        vm.ApplyFallbackFrom(fallbackSource, new IntPtr(0x1234));
        Assert.Equal("New text", vm.SourceText);
        Assert.Equal("Neuer Text", vm.OutputText);
        Assert.Equal("Raw error detail", vm.StatusDetail);
        Assert.Equal(ProviderErrors.ProvidersTab, vm.StatusSettingsTab);
        Assert.False(vm.IsOutputStale);
        await Task.Delay(80, TestContext.Current.CancellationToken);
        Assert.False(vm.IsBusy);
        Assert.Equal("Paste failed", vm.Status);
    }

    [Fact]
    public async Task QuickTranslateDebouncesEditsWhileBusyAndApplyFallbackRefreshesSecretBanner()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenSources = new List<string>();

        async IAsyncEnumerable<string> FirstStream(string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            seenSources.Add(text);
            firstStarted.TrySetResult();
            await releaseFirst.Task.WaitAsync(ct);
            yield return "first:" + text;
        }

        async IAsyncEnumerable<string> FastStream(string text)
        {
            seenSources.Add(text);
            await Task.Yield();
            yield return "fast:" + text;
        }

        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            SourceLang = "en",
            TargetLang = "de",
            QuickTranslateProtectSecrets = true,
            SkipSecretCheckForLocalProviders = true,
            Providers =
            [
                new ProviderConfig { Name = "Cloud", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m-cloud" },
                new ProviderConfig { Name = "Local", BaseUrl = "http://localhost:11434/v1", Model = "m-local" },
            ],
        };
        var service = new SettingsService(settings);
        var provider = new ScriptedQuickProvider(call => call == 1
            ? FirstStream("hello w", CancellationToken.None)
            : FastStream("hello world"));
        using var coordinator = new TranslationCoordinator(provider, settings, new History());
        using var vm = new QuickTranslateViewModel(service, coordinator) { AutoRetranslateDelayMs = 30 };

        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "de");
        vm.SourceText = "hello w";
        var firstRun = vm.TranslateCommand.ExecuteAsync(null);
        await firstStarted.Task;

        // Edit SourceText while the first translation is still in flight -> debounce must schedule and run for "hello world".
        vm.SourceText = "hello world";
        releaseFirst.TrySetResult();
        await firstRun;

        for (var i = 0; i < 60 && vm.OutputText != "fast:hello world"; i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("fast:hello world", vm.OutputText);

        // ApplyFallbackFrom into a pinned popup that had a local model override must restore the secret warning banner.
        var secretText = "Use token ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 now";
        vm.PickModel(new QuickModelChoice("Local", "m-local", "Local · m-local", false));
        using var headless = new QuickTranslateViewModel(service, coordinator) { AutoRetranslateDelayMs = 0 };
        headless.LoadTrigger(secretText, IntPtr.Zero);
        Assert.True(headless.IsSecretBlocked);

        vm.ApplyFallbackFrom(headless, IntPtr.Zero);
        Assert.True(vm.HasSecretWarning);
        Assert.True(vm.IsSecretBlocked);
    }

    sealed class RoutingDetectStub(
        Func<string, bool, string> onDetect,
        Func<string, bool, (string, string)>? onTranslit = null) : ITranslationProvider
    {
        public List<string> DetectUrls { get; } = [];
        public List<string> TranslitUrls { get; } = [];

        public async IAsyncEnumerable<string> TranslateAsync(
            string text, string from, string to, TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onTruncated = null)
        {
            await Task.Yield();
            yield return $"ok:{from}->{to}";
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            DetectUrls.Add("basic");
            return Task.FromResult(onDetect("basic", false));
        }

        public Task<string> DetectWithRouteAsync(string text, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            DetectUrls.Add(routeOverride.BaseUrl);
            return Task.FromResult(onDetect(routeOverride.BaseUrl, true));
        }

        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(
            string source, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", new List<Alternative>()));

        public Task<List<WordInsight>> InsightsAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(new List<WordInsight>());

        public Task<string> ApplyInsightAsync(
            string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(existing);

        public Task<string> BackTranslateAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(source);

        public Task<(string Source, string Translation)> TransliterationAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            TranslitUrls.Add("basic");
            return Task.FromResult(onTranslit?.Invoke("basic", false) ?? ("", ""));
        }

        public Task<(string Source, string Translation)> TransliterationWithRouteAsync(
            string source, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            TranslitUrls.Add(routeOverride.BaseUrl);
            return Task.FromResult(onTranslit?.Invoke(routeOverride.BaseUrl, true) ?? ("", ""));
        }
    }

    sealed class TimeoutMessageHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task DetectUsesRouteOverrideFallsBackFromUnreachableBasicAndReportsActualFailingHost()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "Local", BaseUrl = "http://127.0.0.1:11434/v1", Model = "translategemma:4b" },
                new ProviderConfig { Name = "Opper", BaseUrl = "https://api.opper.ai/v1", ApiKey = "op-key", Model = "melious/glm-5.3-flash" },
            ],
            BasicProvider = "Local",
            StandardProvider = "Opper",
        };
        var stub = new RoutingDetectStub(
            onDetect: (url, isOverride) =>
            {
                if (!isOverride)
                    throw new HttpRequestException("refused", new System.Net.Sockets.SocketException(10061));
                return "en";
            },
            onTranslit: (url, isOverride) =>
            {
                if (!isOverride)
                    throw new HttpRequestException("refused", new System.Net.Sockets.SocketException(10061));
                return ("privet", "hello");
            });
        using var coordinator = new TranslationCoordinator(stub, settings, new History());

        // 1. Explicit Quick Translate override detects directly on the override route without hitting Basic.
        var overrideRoute = settings.RouteFor("Opper", "melious/glm-5.3-flash");
        var overridden = await coordinator.TranslateAsync(
            "ambiguous", "auto", "ru", QualityTier.Basic, _ => { }, saveToHistory: false,
            routeOverride: overrideRoute, detectOnRouteOverride: true);
        Assert.Equal(["https://api.opper.ai/v1"], stub.DetectUrls);
        Assert.Equal("en", overridden.Entry.From);

        // 2. Main Window route snapshot (detectOnRouteOverride: false) tries Basic first and falls back to mainRoute.
        stub.DetectUrls.Clear();
        var fallback = await coordinator.TranslateAsync(
            "ambiguous", "auto", "ru", QualityTier.Standard, _ => { }, saveToHistory: false,
            routeOverride: overrideRoute, detectOnRouteOverride: false);
        Assert.Equal(["basic", "https://api.opper.ai/v1"], stub.DetectUrls);
        Assert.Equal("en", fallback.Entry.From);

        // 3. Transliteration honors useRouteOverride directly and falls back from unreachable Basic otherwise.
        ProviderRoute? usedDirect = null;
        var directTranslit = await coordinator.TransliterationAsync(
            "привет", "hello", "ru", "en", routeOverride: overrideRoute, useRouteOverride: true, onRouteUsed: r => usedDirect = r);
        Assert.Equal(["https://api.opper.ai/v1"], stub.TranslitUrls);
        Assert.Equal(("privet", "hello"), directTranslit);
        Assert.Equal("https://api.opper.ai/v1", usedDirect?.BaseUrl);

        stub.TranslitUrls.Clear();
        ProviderRoute? usedFallback = null;
        var fallbackTranslit = await coordinator.TransliterationAsync(
            "привет", "hello", "ru", "en", routeOverride: overrideRoute, useRouteOverride: false, onRouteUsed: r => usedFallback = r);
        Assert.Equal(["basic", "https://api.opper.ai/v1"], stub.TranslitUrls);
        Assert.Equal(("privet", "hello"), fallbackTranslit);
        Assert.Equal("https://api.opper.ai/v1", usedFallback?.BaseUrl);

        // 4. ProviderErrors.StatusMessage prefers the actual failed request URL attached to the exception over a caller fallback URL.
        var failed = new HttpRequestException("refused", new System.Net.Sockets.SocketException(10061));
        failed.Data[ProviderErrors.RequestUrlDataKey] = "http://127.0.0.1:11434/v1/chat/completions";
        var msg = ProviderErrors.StatusMessage(failed, "Translation failed", "https://api.opper.ai/v1");
        Assert.Contains("127.0.0.1", msg);
        Assert.DoesNotContain("api.opper.ai", msg);

        // 5. HttpClient.Timeout converts to HttpRequestException with the failing request URL attached (never caller-cancelled).
        using var timeoutClient = new HttpClient(new TimeoutMessageHandler()) { Timeout = TimeSpan.FromMilliseconds(40) };
        using var req = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:11434/v1/models");
        var timeoutEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            ProviderHttp.SendAsync(timeoutClient, req, TestContext.Current.CancellationToken));
        Assert.Equal("http://127.0.0.1:11434/v1/models", timeoutEx.Data[ProviderErrors.RequestUrlDataKey]);
        Assert.Contains("127.0.0.1", ProviderErrors.StatusMessage(timeoutEx, "Translation failed", "https://api.opper.ai/v1"));
    }

    [Fact]
    public async Task QuickTranslatePickModelAndQuickRouteDoNotLeakReasoningEffort()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "Reasoning", BaseUrl = "https://reasoning.example.com/v1", ApiKey = "k1", Model = "o3" },
                new ProviderConfig { Name = "Opper", BaseUrl = "https://api.opper.ai/v1", ApiKey = "k2", Model = "glm-5.3-flash" },
            ],
            BestProvider = "Reasoning",
            BestModel = "o3",
            BestEffort = "high",
            TargetLang = "ru",
            QuickTranslateTier = QualityTier.Best,
            QuickTranslateProvider = "Opper",
            QuickTranslateModel = "glm-5.3-flash",
            QuickTranslateEffort = "",
        };

        // Dedicated QuickTranslateRoute on another provider/model must not inherit BestEffort="high".
        var qtRoute = settings.QuickTranslateRoute(QualityTier.Best);
        Assert.Equal("Opper", qtRoute.Provider);
        Assert.Equal("glm-5.3-flash", qtRoute.Model);
        Assert.Equal("", qtRoute.Effort);

        // PickModel from Best (effort="high") to Opper must not leak "high" onto Opper.
        var history = new History();
        var captured = new List<ProviderRoute>();
        var stub = new RouteCapturingStub(r => captured.Add(r));
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history)
        {
            AutoRetranslateDelayMs = 0,
        };
        vm.SelectBestTierCommand.Execute(null);
        vm.PickModel(new QuickModelChoice("Opper", "glm-5.3-flash", "Opper · glm-5.3-flash", false));
        vm.SourceText = "hello";
        await vm.TranslateCommand.ExecuteAsync(null);
        Assert.NotEmpty(captured);
        Assert.Equal("", captured[^1].Effort);

        // ApplyFallbackFrom with a different Tier on a secret-blocked source must not fire an unsolicited translation of old text.
        var countBefore = captured.Count;
        using var headless = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
        headless.LoadTrigger("Use token ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 now", IntPtr.Zero);
        Assert.True(headless.IsSecretBlocked);
        vm.ApplyFallbackFrom(headless, IntPtr.Zero);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(countBefore, captured.Count);
        Assert.True(vm.IsSecretBlocked);
    }

    sealed class RouteCapturingStub(Action<ProviderRoute> onRoute) : ITranslationProvider
    {
        public async IAsyncEnumerable<string> TranslateAsync(
            string text, string from, string to, TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onTruncated = null)
        {
            await Task.Yield();
            yield return "ok";
        }

        public async IAsyncEnumerable<string> TranslateWithRouteAsync(
            string text, string from, string to, TranslationOptions options, QualityTier tier, ProviderRoute routeOverride,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onTruncated = null)
        {
            onRoute(routeOverride);
            await Task.Yield();
            yield return "ok";
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("en");
        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string source, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", new List<Alternative>()));
        public Task<List<WordInsight>> InsightsAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(new List<WordInsight>());
        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(existing);
        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(source);
        public Task<(string Source, string Translation)> TransliterationAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", ""));
    }

    [Fact]
    public void IsoFamilyNormalizationRouteRulesAndScriptDetectionMatchConsistently()
    {
        // Legacy & ISO-639-3 aliases normalize to known catalog codes.
        Assert.Equal("he", OpenAiCompatibleProvider.NormalizeDetectedIso("iw"));
        Assert.Equal("id", OpenAiCompatibleProvider.NormalizeDetectedIso("in"));
        Assert.Equal("yi", OpenAiCompatibleProvider.NormalizeDetectedIso("ji"));
        Assert.Equal("zh", OpenAiCompatibleProvider.NormalizeDetectedIso("cmn"));

        // Generic <-> regional match as one family, while variant <-> variant remains distinct.
        Assert.True(Languages.SameLanguageFamily("zh", "zh_cn"));
        Assert.True(Languages.SameLanguageFamily("en", "en_us"));
        Assert.True(Languages.SameLanguageFamily("no", "nb"));
        Assert.False(Languages.SameLanguageFamily("zh_cn", "zh_tw"));
        Assert.False(Languages.SameLanguageFamily("en_us", "en_gb"));

        // Route rules match zh <-> zh_cn and skip same-family wildcard targets like * -> en_us for "en".
        var settings = new AppSettings
        {
            LanguageRouteRules =
            [
                new LanguageRouteRule { SourceIso = "zh", TargetIso = "en", Enabled = true },
                new LanguageRouteRule { SourceIso = "*", TargetIso = "en_us", Enabled = true },
            ],
        };
        Assert.Equal("en", settings.ResolveLanguageRouteRule("zh_cn", isQuickTranslate: true));
        Assert.Null(settings.ResolveLanguageRouteRule("en", isQuickTranslate: true));
        Assert.Equal("en_us", settings.ResolveLanguageRouteRule("fr", isQuickTranslate: true));

        // Regional target en_us triggers smart fallback when local detector detects "en".
        var smart = LocalLanguageDetector.ResolveSmartTarget("en", "en_us", new AppSettings { SourceLang = "ru" }, null);
        Assert.Equal("ru", smart);

        // Malay (Jawi) ms_arab expects Arabic script, not Latin mismatch.
        Assert.False(LocalLanguageDetector.CheckScriptAndDetect("سلامت داتڠ ك همڤيرن", "ms_arab", out _));
    }

    [Fact]
    public async Task QuickTranslateRuleTargetDoesNotStickAcrossSourceEditsAndClearResetsManualTarget()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "P", BaseUrl = "https://p.example.com/v1", ApiKey = "k", Model = "m" }],
            TargetLang = "ru",
            QuickTranslateTargetLang = "ru",
            LanguageRulesInQuickTranslate = true,
            LanguageRouteRules =
            [
                new LanguageRouteRule { SourceIso = "ru", TargetIso = "en", Enabled = true },
            ],
        };
        var stub = new RoutingDetectStub((_, _) => "de");
        using var coordinator = new TranslationCoordinator(stub, settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, new History())
        {
            AutoRetranslateDelayMs = 0,
        };

        // 1. Russian input triggers rule ru -> en.
        vm.LoadTrigger("Привет, как дела сегодня в городе и на работе", IntPtr.Zero);
        Assert.True(await vm.TranslateAsync());
        Assert.Equal("en", vm.TargetSelected?.Iso);

        // 2. Editing SourceText to German in the same popup restores pinned base target "ru" instead of sticking to "en".
        vm.SourceText = "Guten Tag, wie geht es Ihnen heute in der Stadt und bei der Arbeit";
        Assert.True(await vm.TranslateAsync());
        Assert.Equal("ru", vm.TargetSelected?.Iso);

        // 3. Manual target pick suppresses rules, and ClearSource resets manual override so rules apply again.
        vm.TargetSelected = vm.TargetLanguages.Find(l => l.Iso == "fr");
        vm.ClearSourceCommand.Execute(null);
        vm.SourceText = "Привет, как дела сегодня в городе и на работе";
        Assert.True(await vm.TranslateAsync());
        Assert.Equal("en", vm.TargetSelected?.Iso);
    }
}
