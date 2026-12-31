using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Material.Icons;
using Xunit;

namespace Hakata;

/// <summary>Context of Quick Translate: the text a phrase belongs to goes to the model beside the phrase.</summary>
public partial class SelfTest
{
    const string JapaneseChat = "ゆい: 明日ひま？\nけん: ひまだよ〜\nゆい: じゃあ映画行こうよ！";
    const string RussianAnswer = "Хорошо, тогда завтра в семь у станции";

    sealed class ContextStub : StubTranslationProvider
    {
        public readonly List<(string Text, string To, string Reference)> Sent = [];

        /// <summary>What an answer waits for.</summary>
        public Task Gate = Task.CompletedTask;

        /// <summary>What the end of an answer waits for.</summary>
        public Task Rest = Task.CompletedTask;

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            Sent.Add((text, to, options.ReferenceText));
            await Task.Yield();
            await Gate.WaitAsync(ct);
            yield return "trans";
            await Rest.WaitAsync(ct);
            yield return "lated";
        }
    }

    static async Task WithQuickContext(Func<QuickTranslateViewModel, ContextStub, AppSettings, Task> body)
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "P", BaseUrl = "https://p.example.com/v1", ApiKey = "k", Model = "m" }],
            TargetLang = "ru",
            QuickTranslateTargetLang = "ru",
            Transliteration = false,
        };
        var stub = new ContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
        await body(vm, stub, settings);
    }

    static async Task TranslateQuick(QuickTranslateViewModel vm, string text)
    {
        vm.SourceText = text;
        Assert.True(await vm.TranslateAsync(), vm.Status);
    }

    [Fact]
    public async Task QuickContext_TargetPreview_CanRunWhileATranslationEntersHistory()
    {
        var settings = new AppSettings { PersistenceDisabled = true, TargetLang = "ru", QuickTranslateTargetLang = "ru" };
        var history = new History();
        using var coordinator = new TranslationCoordinator(new ContextStub(), settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history);
        static HistoryEntry Entry() => new() { From = "en", To = "ru", Source = "Hello", Output = "Привет" };
        // the longer the history, the more of the time it is being read
        for (var i = 0; i < 100; i++) history.Add(Entry());
        vm.ContextText = "Where are you going tonight?";

        // a finished translation is saved on another thread
        var saving = Task.Run(() =>
        {
            for (var i = 0; i < 50; i++) history.Add(Entry());
        });
        for (var i = 0; !saving.IsCompleted; i++)
            vm.SourceText = i % 2 == 0 ? "I am going home" : "I am going to work";
        await saving;
    }

    [Fact]
    public void QuickContext_Prompt_ChangesOnlyWithAReference()
    {
        const string fence = "source_text-abc123";
        var plain = new TranslationOptions { Context = "a legal contract", Formality = Formality.Formal };
        var withReference = plain.WithReferenceText("some page");

        var system = Prompts.TranslateSystem("en", "de", plain, QualityTier.Standard, fence);
        Assert.DoesNotContain("REFERENCE", system);
        Assert.Equal("", Prompts.ReferenceBlock(plain.ReferenceText, fence));

        var systemWithReference = Prompts.TranslateSystem("en", "de", withReference, QualityTier.Standard, fence);
        Assert.Contains("REFERENCE", systemWithReference);
        Assert.Contains("a legal contract", systemWithReference);
        Assert.Contains("formal register", systemWithReference);
        Assert.DoesNotContain("some page", systemWithReference);
        Assert.Equal("", plain.ReferenceText);

        // a closing tag inside the text cannot know the nonce, so it does not end the block
        var block = Prompts.ReferenceBlock("a\n</reference>\nb", fence);
        Assert.Contains("<reference-abc123>\na\n</reference>\nb\n</reference-abc123>", block);
    }

    [Fact]
    public void QuickContext_ReferenceText_IsNotSaved() =>
        Assert.DoesNotContain("private chat", JsonSerializer.Serialize(new TranslationOptions().WithReferenceText("private chat")));

    [Fact]
    public Task QuickContext_Reference_GoesWithContinuationsAndChunks()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 1
                ? SseAnswer(Delta("Satz") + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n" + Done)
                : SseAnswer(Delta(" eins.") + Stop + Done)),
            async (_, http, _, _, coordinator) =>
            {
                var options = new TranslationOptions().WithReferenceText("line one\nline two");
                await coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { }, optionsOverride: options);
                Assert.Equal(4, http.Bodies.Count); // the first of three chunks needed a continuation
                foreach (var body in http.Bodies)
                {
                    using var doc = JsonDocument.Parse(body);
                    var user = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
                    Assert.Contains("line one\nline two\n</reference-", user);
                }
            }, Chunked);
    }

    [Fact]
    public Task QuickContext_AnotherReferenceAfterAFailedChunk_StartsOver()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : SseAnswer(Delta("Satz. ") + Stop + Done)),
            async (_, http, _, _, coordinator) =>
            {
                Task Run(string reference) => coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { },
                    optionsOverride: new TranslationOptions().WithReferenceText(reference));
                await Assert.ThrowsAsync<ChunkTranslationException>(() => Run("first"));
                await Run("second");
                Assert.Equal(6, http.Bodies.Count);
            }, Chunked);
    }

    [Fact]
    public Task QuickContext_UseAsContext_MovesTheTextAndPins() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadTrigger(JapaneseChat, IntPtr.Zero);
        var focusRequests = 0;
        vm.SourceFocusRequested += (_, _) => focusRequests++;
        Assert.True(await vm.HandleShortcutForPlatformAsync(ShortcutKey.K, ctrl: true, shift: false, isMacOsOverride: false));

        Assert.Equal(JapaneseChat, vm.ContextText);
        Assert.Equal("", vm.SourceText);
        Assert.Equal("", vm.OutputText);
        Assert.True(vm.IsContextVisible);
        Assert.True(vm.IsPinned);
        Assert.Equal(1, focusRequests);

        // the next capture reuses the pinned popup and keeps the context
        vm.LoadTrigger("映画", IntPtr.Zero, preserveSession: true);
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.Equal(("映画", "ru", JapaneseChat), stub.Sent[^1]);

        vm.ClearContextCommand.Execute(null);
        Assert.False(vm.IsContextVisible);
        Assert.True(await vm.TranslateAsync());
        Assert.Equal("", stub.Sent[^1].Reference);
    });

    [Fact]
    public Task QuickContext_AnswerGoesToTheLanguageOfTheContext_AndReadingBack() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadTrigger(JapaneseChat, IntPtr.Zero);
        vm.UseAsContextCommand.Execute(null);

        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", stub.Sent[^1].To);
        await TranslateQuick(vm, "じゃあ映画行こうよ");
        Assert.Equal("ru", stub.Sent[^1].To);
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", stub.Sent[^1].To);

        // a language the user picked wins
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "fr");
        await TranslateQuick(vm, RussianAnswer + " опять");
        Assert.Equal("fr", stub.Sent[^1].To);
    });

    /// <summary>The user reads in Russian although the default target is English: neither taking the text as context
    /// nor an answer to it may change what the next capture is translated to.</summary>
    [Fact]
    public Task QuickContext_PickedLanguage_StaysForTheNextCaptures() => WithQuickContext(async (vm, stub, settings) =>
    {
        settings.QuickTranslateTargetLang = "en";
        settings.QuickTranslateFallbackLang = "en";
        vm.LoadTrigger(JapaneseChat, IntPtr.Zero);
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ru");
        vm.UseAsContextCommand.Execute(null);

        vm.LoadTrigger("いいね！何時にする？", IntPtr.Zero, preserveSession: true);
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.Equal("ru", stub.Sent[^1].To);

        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", stub.Sent[^1].To);
        vm.LoadTrigger("じゃあ映画行こうよ", IntPtr.Zero, preserveSession: true);
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.Equal("ru", stub.Sent[^1].To);

        // a locked source language must not end up as Russian to Russian
        await TranslateQuick(vm, RussianAnswer);
        vm.LockDetectedCommand.Execute(null);
        await TranslateQuick(vm, RussianAnswer + " опять");
        Assert.Equal("ja", stub.Sent[^1].To);
        vm.LoadTrigger(RussianAnswer, IntPtr.Zero, preserveSession: true);
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.Equal("ja", stub.Sent[^1].To);
    });

    [Fact]
    public Task QuickContext_SourceSetToTheLanguageOfTheContext_TranslatesToThePickedOne() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadTrigger(JapaneseChat, IntPtr.Zero);
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "fr");
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ru");
        vm.UseAsContextCommand.Execute(null);
        await TranslateQuick(vm, RussianAnswer);

        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "ja");
        await TranslateQuick(vm, "じゃあ映画行こうよ");
        Assert.Equal("ru", stub.Sent[^1].To);
    });

    /// <summary>A failed paste shows its own translation in the pinned popup; the language picked there before is history.</summary>
    [Fact]
    public Task QuickContext_FailedPaste_KeepsItsOwnTarget() => WithQuickContext((pinned, stub, _) => WithQuickContext(async (headless, _, _) =>
    {
        pinned.LoadTrigger(JapaneseChat, IntPtr.Zero);
        pinned.TargetSelected = pinned.TargetLanguages.First(l => l.Iso == "fr");
        pinned.TargetSelected = pinned.TargetLanguages.First(l => l.Iso == "ru");
        pinned.UseAsContextCommand.Execute(null);
        await TranslateQuick(pinned, RussianAnswer);

        headless.TargetSelected = headless.TargetLanguages.First(l => l.Iso == "en");
        await TranslateQuick(headless, "いいね！何時にする？");
        pinned.ApplyFallbackFrom(headless, IntPtr.Zero);
        Assert.True(await pinned.TranslateAsync(), pinned.Status);
        Assert.Equal("en", stub.Sent[^1].To);

        pinned.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: true);
        Assert.Equal("", pinned.SourceText); // the phrase was captured, not typed
    }));

    /// <summary>The buttons follow the notifications, so a right value nobody is told about leaves them disabled.</summary>
    [Fact]
    public Task QuickContext_FailedPaste_CanBePastedFromThePinnedPopup() => WithQuickContext((pinned, _, _) => WithQuickContext(async (headless, _, _) =>
    {
        pinned.MacOsAccessibilityOverride = () => true;
        pinned.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        await TranslateQuick(pinned, RussianAnswer);
        headless.CopyContextFrom(pinned);
        await TranslateQuick(headless, "いいね！何時にする？");

        var shown = new Dictionary<string, bool>();
        pinned.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(pinned.CanCopy)) shown["copy"] = pinned.CanCopy;
            if (e.PropertyName is nameof(pinned.CanInsert)) shown["paste"] = pinned.CanInsert;
        };
        pinned.ApplyFallbackFrom(headless, new IntPtr(8));
        Assert.Equal((true, true), (shown["copy"], shown["paste"]));

        // the same phrase and the same translation once more, only the context is another one
        pinned.ContextText += "\nКен: я";
        Assert.Equal((false, false), (shown["copy"], shown["paste"]));
        headless.CopyContextFrom(pinned);
        Assert.True(await headless.TranslateAsync(), headless.Status);
        pinned.ApplyFallbackFrom(headless, new IntPtr(8));
        Assert.Equal((true, true), (shown["copy"], shown["paste"]));
    }));

    [Fact]
    public Task QuickContext_Language_SurvivesANoteButNotAnotherContext() => WithQuickContext(async (vm, stub, settings) =>
    {
        settings.QuickTranslateFallbackLang = "en";
        vm.LoadTrigger("行けたら行く", IntPtr.Zero);
        vm.UseAsContextCommand.Execute(null);
        vm.ContextText += "\nЯ мужчина, а это пишет моя начальница, с которой мы давно работаем";
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", stub.Sent[^1].To);

        vm.ClearContextCommand.Execute(null);
        vm.SourceText = "OK 42"; // nothing to detect a language from
        vm.UseAsContextCommand.Execute(null);
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("en", stub.Sent[^1].To);
    });

    [Fact]
    public Task QuickContext_RouteRule_WinsOverTheLanguageOfTheContext() => WithQuickContext(async (vm, stub, settings) =>
    {
        settings.LanguageRulesInQuickTranslate = true;
        settings.LanguageRouteRules = [new LanguageRouteRule { SourceIso = "ru", TargetIso = "en", Enabled = true }];
        vm.LoadTrigger(JapaneseChat, IntPtr.Zero);
        vm.UseAsContextCommand.Execute(null);
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("en", stub.Sent[^1].To);
    });

    [Fact]
    public Task QuickContext_Secrets_AreHiddenFromTheModel() => WithQuickContext(async (vm, stub, settings) =>
    {
        const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        vm.SourceText = $"The key is {secret} here.";
        vm.UseAsContextCommand.Execute(null);
        await TranslateQuick(vm, "Where is the key?");
        Assert.DoesNotContain(secret, stub.Sent[^1].Reference);
        Assert.Contains(SecretGuard.MaskText, stub.Sent[^1].Reference);

        settings.QuickTranslateProtectSecrets = false;
        await TranslateQuick(vm, "Where is it?");
        Assert.Contains(secret, stub.Sent[^1].Reference);
    });

    [Fact]
    public Task QuickContext_LongText_KeepsItsEnd() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.SourceText = "OLDEST " + string.Join('\n', Enumerable.Repeat("a line of the page", 400)) + " NEWEST";
        vm.UseAsContextCommand.Execute(null);
        Assert.Equal(Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars), vm.ContextNotice);
        await TranslateQuick(vm, "Short phrase here");
        var reference = stub.Sent[^1].Reference;
        Assert.InRange(reference.Length, QuickTranslateViewModel.MaxContextChars / 2, QuickTranslateViewModel.MaxContextChars);
        Assert.EndsWith("NEWEST", reference);
        Assert.DoesNotContain("OLDEST", reference);
    });

    [Fact]
    public Task QuickContext_EditedContext_WaitsForCtrlEnter() => WithQuickContext(async (vm, stub, _) =>
    {
        var prompt = ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt"));
        vm.MacOsAccessibilityOverride = () => true;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal((false, true), (vm.IsOutputStale, vm.CanInsert));

        vm.AutoRetranslateDelayMs = 1;
        vm.ContextText += "\nIch bin Ken";
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Single(stub.Sent);
        Assert.Equal((true, false, prompt), (vm.IsOutputStale, vm.CanInsert, vm.Status));
        vm.ContextText = JapaneseChat; // back to the context the translation was made with
        Assert.Equal((false, true, ""), (vm.IsOutputStale, vm.CanInsert, vm.Status));

        vm.ContextText += "\nIch bin Ken";
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.EndsWith("Ich bin Ken", stub.Sent[^1].Reference);
        Assert.Equal((false, true), (vm.IsOutputStale, vm.CanInsert));
    });

    [Fact]
    public Task QuickContext_Capture_IsNotTranslated_AndItsLanguageIsKnown() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        Assert.Empty(stub.Sent);
        Assert.Equal((JapaneseChat, ""), (vm.ContextText, vm.SourceText));
        Assert.True(vm.IsPinned && vm.IsContextVisible);
        Assert.Equal(new IntPtr(7), vm.TargetWindow);
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal(("ja", JapaneseChat), (stub.Sent[^1].To, stub.Sent[^1].Reference));

        // nothing was selected: the old context stays
        vm.LoadContext("", new IntPtr(7), preserveSession: true);
        Assert.Equal(JapaneseChat, vm.ContextText);

        const string german = "Können Sie mir bitte bis morgen die Rechnung und die Lieferadresse schicken?";
        vm.LoadContext(german, new IntPtr(7), preserveSession: true);
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal(("de", german), (stub.Sent[^1].To, stub.Sent[^1].Reference));

        // too short for a confident guess, but any other language would be worse
        vm.LoadContext("小王：明天来吗？\n小李：来，八点", new IntPtr(7), preserveSession: true);
        await TranslateQuick(vm, RussianAnswer);
        Assert.StartsWith("zh", stub.Sent[^1].To);
    });

    [Fact]
    public Task QuickContext_Typing_SendsNothingByItself() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.InsertAsync = (_, _) => Task.FromResult(true);
        vm.MacOsAccessibilityOverride = () => true;
        vm.AutoRetranslateDelayMs = 1;
        async Task AssertNothingIsSent(int sent)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Equal(sent, stub.Sent.Count);
        }

        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        vm.SourceText = RussianAnswer;
        await AssertNothingIsSent(0);
        vm.ContextText += "\nТанака: я";
        await AssertNothingIsSent(0);
        vm.LoadContext("Nos vemos mañana en la estación", new IntPtr(7), preserveSession: true);
        await AssertNothingIsSent(0);

        Assert.True(await vm.TranslateAsync(), vm.Status);
        vm.SourceText += " или в восемь"; // an edit of a translated reply that is not pasted yet
        await AssertNothingIsSent(1);
        Assert.Equal((false, false, ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt"))), (vm.CanInsert, vm.CanCopy, vm.Status));
        Assert.True(await vm.TranslateAsync(), vm.Status);

        await vm.InsertCommand.ExecuteAsync(null);
        vm.SourceText = "Следующий ответ"; // typed over the pasted one
        await AssertNothingIsSent(2);
        vm.OutputText = ""; // the old translation deleted by hand
        vm.SourceText += "!";
        await AssertNothingIsSent(2);

        vm.LoadTrigger("いいね！", new IntPtr(7), preserveSession: true);
        await UntilTrue(() => stub.Sent.Count == 3 && !vm.IsBusy);
        vm.SourceText = "Следующий ответ"; // typed over a captured phrase
        await AssertNothingIsSent(3);

        vm.LoadTrigger("key sk-proj-abcdefghijklmnopqrstuvwxyz0123456789ABCD", new IntPtr(7), preserveSession: true);
        await vm.MaskAndTranslateCommand.ExecuteAsync(null);
        Assert.Equal(4, stub.Sent.Count);
        Assert.DoesNotContain("abcdefghijklmnop", stub.Sent[^1].Text);
        vm.SourceText = "Следующий ответ"; // typed over a captured phrase with a hidden secret
        await AssertNothingIsSent(4);

        // An ordinary popup again: it translates the changed text, or the old translation could be pasted instead.
        vm.ClearContextCommand.Execute(null);
        await UntilTrue(() => stub.Sent.Count == 5 && !vm.IsBusy);
        Assert.Equal((vm.SourceText, ""), (stub.Sent[^1].Text, stub.Sent[^1].Reference));
        vm.SourceText += "!";
        await UntilTrue(() => stub.Sent.Count == 6 && !vm.IsBusy);
    });

    /// <summary>Emptying the context box for a moment, to type another context, does not send the reply.</summary>
    [Fact]
    public Task QuickContext_RetypedContext_SendsNothing() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        await TranslateQuick(vm, RussianAnswer);
        vm.AutoRetranslateDelayMs = 100;
        vm.ContextText = "";
        vm.ContextText = "N";
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Single(stub.Sent);
    });

    /// <summary>Whatever happened to the text before it, a reply that is still being written stays on the computer.</summary>
    [Theory]
    [InlineData("the context changes")]
    [InlineData("copied while streaming")]
    [InlineData("a paste is running")]
    public Task QuickContext_Draft_IsNotSentWhen(string situation) => WithQuickContext(async (vm, stub, _) =>
    {
        const string draft = "Следующий ответ";
        var permission = new TaskCompletionSource<bool>();
        vm.InsertAsync = (_, _) => permission.Task;
        vm.MacOsAccessibilityOverride = () => true;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        vm.AutoRetranslateDelayMs = 200;
        if (situation == "copied while streaming")
        {
            var rest = new TaskCompletionSource();
            stub.Rest = rest.Task;
            stub.Gate = Task.Delay(100, TestContext.Current.CancellationToken); // the first 60 ms are not shown
            vm.SourceText = RussianAnswer;
            var running = vm.TranslateAsync();
            await UntilTrue(() => vm.HasOutput);
            vm.CopyCommand.Execute(null);
            rest.SetResult();
            await running;
        }
        else
            await TranslateQuick(vm, RussianAnswer);

        var pasting = Task.CompletedTask;
        switch (situation)
        {
            case "the context changes":
                vm.CopyCommand.Execute(null);
                break;
            case "a paste is running":
                pasting = vm.InsertCommand.ExecuteAsync(null);
                break;
        }
        vm.SourceText = draft;
        if (situation == "the context changes")
            vm.LoadContext("Nos vemos mañana en la estación", new IntPtr(7), preserveSession: true);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(stub.Sent, sent => sent.Text == draft);
        Assert.Equal(draft, vm.SourceText);

        await vm.HandleShortcutForPlatformAsync(ShortcutKey.Enter, ctrl: true, shift: false, isMacOsOverride: false);
        Assert.Equal(draft, stub.Sent[^1].Text);
        permission.SetResult(true);
        await pasting;
    });

    /// <summary>A context changes no key: Ctrl+Enter translates and never pastes, Enter outside the text boxes pastes.</summary>
    [Fact]
    public Task QuickContext_Keys_AreTheSameAsWithoutAContext() => WithQuickContext(async (vm, stub, _) =>
    {
        var pasted = 0;
        vm.InsertAsync = (_, _) => { pasted++; return Task.FromResult(true); };
        vm.MacOsAccessibilityOverride = () => true;
        vm.IsPinned = true;
        Task Press(bool ctrl) => vm.HandleShortcutForPlatformAsync(ShortcutKey.Enter, ctrl, shift: false,
            allowBareEnter: !ctrl, isMacOsOverride: false);

        vm.TargetWindow = new IntPtr(7);
        vm.SourceText = RussianAnswer;
        await Press(ctrl: true);
        await Press(ctrl: true);
        Assert.Equal((2, 0), (stub.Sent.Count, pasted));
        var pasteTip = vm.PasteTip;

        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
        await Press(ctrl: true);
        await Press(ctrl: true);
        Assert.Equal((4, 0), (stub.Sent.Count, pasted));
        Assert.Equal(pasteTip, vm.PasteTip);
        await Press(ctrl: false);
        Assert.Equal((4, 1), (stub.Sent.Count, pasted));
    });

    [Fact]
    public Task QuickContext_Capture_KeepsAReplyThatIsNotSentYet() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.InsertAsync = (_, _) => Task.FromResult(true);
        vm.MacOsAccessibilityOverride = () => true;
        vm.LoadTrigger("映画", new IntPtr(7));
        vm.IsPinned = true;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
        Assert.Equal("", vm.SourceText); // a captured phrase is still in the other window

        await TranslateQuick(vm, RussianAnswer);
        vm.LoadContext("", new IntPtr(7), preserveSession: true); // nothing was selected
        Assert.Equal((JapaneseChat, RussianAnswer, "translated"), (vm.ContextText, vm.SourceText, vm.OutputText));

        vm.AutoRetranslateDelayMs = 1;
        var before = stub.Sent.Count;
        vm.LoadContext("Nos vemos mañana en la estación", new IntPtr(7), preserveSession: true);
        Assert.Equal(RussianAnswer, vm.SourceText);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal((before, false), (stub.Sent.Count, vm.CanInsert)); // made with the old context
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.Equal((RussianAnswer, "es", vm.ContextText), stub.Sent[^1]);

        await vm.InsertCommand.ExecuteAsync(null);
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
        Assert.Equal("", vm.SourceText); // sent: the next reply starts empty

        await TranslateQuick(vm, RussianAnswer);
        vm.CopyCommand.Execute(null);
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
        Assert.Equal("", vm.SourceText);
    });

    /// <summary>A paste may wait for a permission dialog, and the next reply is typed meanwhile.</summary>
    [Fact]
    public Task QuickContext_Capture_KeepsAReplyTypedDuringAPaste() => WithQuickContext(async (vm, _, _) =>
    {
        var permission = new TaskCompletionSource<bool>();
        vm.InsertAsync = (_, _) => permission.Task;
        vm.MacOsAccessibilityOverride = () => true;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        await TranslateQuick(vm, "Первый ответ");
        var pasting = vm.InsertCommand.ExecuteAsync(null);
        await TranslateQuick(vm, RussianAnswer);
        permission.SetResult(true);
        await pasting;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
        Assert.Equal(RussianAnswer, vm.SourceText);
    });

    /// <summary>The shown translation belongs to the previous reply until the next one is translated.</summary>
    [Fact]
    public Task QuickContext_NewReply_IsNotReplacedByTheOldTranslation() => WithQuickContext(async (vm, stub, settings) =>
    {
        settings.ContextHotkey = "Ctrl+Alt+J";
        var hint = ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt"));
        var paste = Task.FromResult(true);
        vm.InsertAsync = (_, _) => paste;
        vm.MacOsAccessibilityOverride = () => true;
        var copied = 0;
        vm.CopyRequested += _ => copied++;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        await TranslateQuick(vm, RussianAnswer);
        await vm.InsertCommand.ExecuteAsync(null);
        Assert.Equal((true, NextReplyStatus("Quick_ToastPasted")), (vm.CanInsert, vm.Status));

        vm.SourceText = "Следующий ответ";
        Assert.Equal((false, hint, hint), (vm.CanInsert, vm.Status, vm.PasteTip));
        vm.CopyCommand.Execute(null);
        await vm.HandleShortcutForPlatformAsync(ShortcutKey.Enter, ctrl: false, shift: false, allowBareEnter: true, isMacOsOverride: false);
        Assert.Equal(0, copied);

        vm.SourceText = RussianAnswer; // back to the text the translation belongs to
        Assert.Equal((true, ""), (vm.CanInsert, vm.Status));

        vm.SourceText = "Следующий ответ";
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.True(vm.CanInsert);
        Assert.NotEqual(hint, vm.Status);

        // the next reply is typed while this one is being pasted
        await Task.Delay(600, TestContext.Current.CancellationToken); // a paste right after a paste is a double click
        var permission = new TaskCompletionSource<bool>();
        paste = permission.Task;
        var pasting = vm.InsertCommand.ExecuteAsync(null);
        vm.SourceText = "Третий ответ";
        Assert.Equal(Loc.T("VM_Quick_Pasting"), vm.Status);
        permission.SetResult(true);
        await pasting;
        Assert.Equal((false, hint), (vm.CanInsert, vm.Status));

        // and while a captured phrase is being translated
        var gate = new TaskCompletionSource();
        stub.Gate = gate.Task;
        vm.LoadTrigger("いいね！", new IntPtr(7), preserveSession: true);
        vm.SourceText = "Четвёртый ответ";
        gate.SetResult();
        await UntilTrue(() => !vm.IsBusy);
        Assert.Equal((false, hint), (vm.CanInsert, vm.Status));
    });

    static string NextReplyStatus(string key) =>
        Loc.T("Quick_NextReplyStatus", Loc.T(key), GlobalHotkeyParser.FormatDisplay("Ctrl+Alt+J"));

    /// <summary>After a reply is sent, the status names the key that leads to the next one, if there is such a key.</summary>
    [Fact]
    public Task QuickContext_Status_NamesTheKeyOfTheNextReply() => WithQuickContext(async (vm, _, settings) =>
    {
        settings.ContextHotkey = "Ctrl+Alt+J";
        vm.IsPinned = true;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        await TranslateQuick(vm, RussianAnswer);
        vm.CopyCommand.Execute(null);
        Assert.Equal(NextReplyStatus("VM_Quick_Copied"), vm.Status);

        settings.GlobalHotkeyEnabled = false;
        vm.CopyCommand.Execute(null);
        Assert.Equal(Loc.T("VM_Quick_Copied"), vm.Status);
        settings.GlobalHotkeyEnabled = true;
        settings.ContextHotkey = "";
        vm.CopyCommand.Execute(null);
        Assert.Equal(Loc.T("VM_Quick_Copied"), vm.Status);

        settings.ContextHotkey = "Ctrl+Alt+J";
        vm.ClearContextCommand.Execute(null);
        vm.CopyCommand.Execute(null);
        Assert.Equal(Loc.T("VM_Quick_Copied"), vm.Status);
    });

    [Fact]
    public Task QuickContext_FailureHalfway_KeepsItsError_WhenTheTextHasChanged() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        var rest = new TaskCompletionSource();
        stub.Rest = rest.Task;
        stub.Gate = Task.Delay(100, TestContext.Current.CancellationToken); // the first 60 ms are not shown
        vm.SourceText = RussianAnswer;
        var running = vm.TranslateAsync();
        await UntilTrue(() => vm.HasOutput);
        vm.SourceText += "!";
        rest.SetException(new HttpRequestException("no network"));
        Assert.False(await running);
        Assert.True(vm.HasOutput && vm.IsError, vm.Status);
    });

    /// <summary>In a popup opened from the tray, where no text was ever captured.</summary>
    [Fact]
    public Task QuickContext_FailedTranslation_KeepsItsError() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.SourceText = JapaneseChat;
        vm.UseAsContextCommand.Execute(null);
        stub.Gate = Task.FromException(new HttpRequestException("no network"));
        vm.SourceText = RussianAnswer;
        Assert.False(await vm.TranslateAsync());
        Assert.True(vm.IsError, vm.Status);
        Assert.NotEqual(ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt")), vm.Status);
    });

    /// <summary>A translation the user stopped and pasted anyway is sent like any other.</summary>
    [Fact]
    public Task QuickContext_StoppedTranslation_CountsAsSentAfterThePaste() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.InsertAsync = (_, _) => Task.FromResult(true);
        vm.MacOsAccessibilityOverride = () => true;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        stub.Rest = new TaskCompletionSource().Task;
        stub.Gate = Task.Delay(100, TestContext.Current.CancellationToken); // the first 60 ms are not shown
        vm.SourceText = RussianAnswer;
        var running = vm.TranslateAsync();
        await UntilTrue(() => vm.HasOutput);
        vm.CancelCommand.Execute(null);
        await running;
        Assert.Equal((true, Loc.T("VM_Translate_Cancelled")), (vm.CanInsert, vm.Status));
        vm.SourceText += "!";
        vm.SourceText = RussianAnswer;
        Assert.Equal((true, ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt"))), (vm.CanInsert, vm.Status)); // still only a part

        await vm.InsertCommand.ExecuteAsync(null);
        vm.SourceText = "Следующий ответ";
        Assert.Equal((false, ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt"))), (vm.CanInsert, vm.Status));
        vm.SourceText = RussianAnswer;
        vm.LoadContext("another chat", new IntPtr(7), preserveSession: true);
        Assert.Equal("", vm.SourceText);
    });

    [Fact]
    public Task QuickContext_WithoutAContext_AnOldTranslationCanStillBePasted() => WithQuickContext(async (vm, _, _) =>
    {
        vm.InsertAsync = (_, _) => Task.FromResult(true);
        vm.MacOsAccessibilityOverride = () => true;
        vm.AutoRetranslateDelayMs = 60_000;
        vm.TargetWindow = new IntPtr(7);
        vm.IsPinned = true;
        await TranslateQuick(vm, RussianAnswer);
        await vm.InsertCommand.ExecuteAsync(null);
        vm.SourceText = "Следующий ответ";
        Assert.Equal((true, Loc.T("Quick_ToastPasted")), (vm.CanInsert, vm.Status));
    });

    [Fact]
    public Task QuickContext_Placeholder_SaysWhereAnAnswerGoes() => WithQuickContext((vm, _, settings) =>
    {
        Assert.Equal(ShortcutPlatform.FormatShortcut(Loc.T("Quick_SourcePlaceholder")), vm.SourcePlaceholder);
        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        Assert.Equal(Loc.T("Quick_SourceAnswerPlaceholder", LanguageNames.Label("ja")), vm.SourcePlaceholder);

        settings.LanguageRouteRules = [new LanguageRouteRule { SourceIso = "ru", TargetIso = "en" }]; // wins over the context
        Assert.Equal(Loc.T("Quick_SourcePhrasePlaceholder"), vm.SourcePlaceholder);
        settings.LanguageRouteRules = [];

        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ja"); // an answer is not written in Japanese then
        Assert.Equal(Loc.T("Quick_SourcePhrasePlaceholder"), vm.SourcePlaceholder);
        return Task.CompletedTask;
    });

    [Fact]
    public void QuickContext_Hotkey_IsNeverTheSameAsTheMainOne()
    {
        var settings = new AppSettings { GlobalHotkey = "Ctrl+Alt+K", ContextHotkey = "alt+ctrl+k" };
        SettingsNormalizer.Normalize(settings);
        Assert.Equal(("Ctrl+Alt+K", ""), (settings.GlobalHotkey, settings.ContextHotkey));

        var provider = new ProviderConfig { Name = "P", BaseUrl = "https://p.example.com/v1", ApiKey = "k", Model = "m" };
        string? Error(string context) => SettingsValidator.ValidateDetailed([provider], [], "", "", "", [],
            globalHotkeyEnabled: true, globalHotkey: "Ctrl+Alt+K", contextHotkey: context)?.Message;
        Assert.Equal(Loc.T("Hotkey_Error_SameAsContext"), Error("Ctrl+Alt+K"));
        Assert.NotNull(Error("NotAHotkey"));
        Assert.Null(Error("Ctrl+Alt+J"));
        Assert.Null(Error(""));
    }

    [Fact]
    public Task QuickContext_ManualReplaceAndShortChinesePaste_UpdatesLanguage() => WithQuickContext(async (vm, stub, _) =>
    {
        // Pasting short Han-only Chinese (confidence 0.65) directly into an empty context box detects Chinese.
        vm.ContextText = "小王：明天来吗？\n小李：来，八点";
        await TranslateQuick(vm, RussianAnswer);
        Assert.StartsWith("zh", stub.Sent[^1].To);

        // Japanese IME committing Han before Kana must not lock the context to Chinese.
        vm.ClearContextCommand.Execute(null);
        vm.ContextText = "設定画面";
        vm.ContextText = "設定画面を開いてください";
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", stub.Sent[^1].To);

        // Replacing the whole context in one step (Ctrl+A, Ctrl+V) switches to the new context's language.
        vm.ContextText = "Können Sie mir bitte bis morgen die Rechnung und die Lieferadresse schicken?";
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("de", stub.Sent[^1].To);

        vm.ContextText = JapaneseChat;
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", stub.Sent[^1].To);
    });

    [Fact]
    public Task QuickContext_CopyTipBareEnterAndSourceAutoSwap_BehaveConsistently() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.MacOsAccessibilityOverride = () => true;
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        await TranslateQuick(vm, RussianAnswer);

        vm.SourceText = "Следующий ответ";
        Assert.Equal(ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt")), vm.CopyTip);
        Assert.False(vm.WillHandleShortcutForPlatform(ShortcutKey.Enter, ctrl: false, shift: false, allowBareEnter: true, isMacOsOverride: false));
        Assert.False(await vm.HandleShortcutForPlatformAsync(ShortcutKey.Enter, ctrl: false, shift: false, allowBareEnter: true, isMacOsOverride: false));

        // Auto-swapping target when picking SourceSelected == TargetSelected must clear pickedTargetIso.
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ru");
        await TranslateQuick(vm, RussianAnswer); // target flips to "ja", pickedTargetIso becomes "ru"
        Assert.Equal("ja", stub.Sent[^1].To);
        vm.SourceText = "";
        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "fr");
        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "ja"); // auto-swaps target to "fr"
        await TranslateQuick(vm, "じゃあ映画行こうよ");
        Assert.Equal("fr", stub.Sent[^1].To);

        // Clearing source resets userPickedTargetManually and notifies SourcePlaceholder.
        var placeholderNotified = false;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.SourcePlaceholder)) placeholderNotified = true; };
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "fr");
        Assert.Equal(Loc.T("Quick_SourcePhrasePlaceholder"), vm.SourcePlaceholder);
        placeholderNotified = false;
        vm.ClearSourceCommand.Execute(null);
        Assert.True(placeholderNotified);
        Assert.Equal(Loc.T("Quick_SourceAnswerPlaceholder", LanguageNames.Label("ja")), vm.SourcePlaceholder);
    });

    [AvaloniaFact]
    public Task QuickContext_Hotkey_InEmptyActivePopup_OpensContextBox() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        popup.Activate();
        Dispatcher.UIThread.RunJobs();
        Assert.True(popup.IsActive);
        Assert.False(vm.IsContextVisible);

        await coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger("", IntPtr.Zero, default, FromDoubleCopy: false, AsContext: true));
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsContextVisible && vm.IsPinned);
    });

    [AvaloniaFact]
    public Task QuickContext_Hotkey_InAlreadyActivePopup_DoesNotReselectOnLaterActivation() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger(JapaneseChat, new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100, AsContext: true));
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        vm.InsertAsync = (_, _) => Task.FromResult(true);
        vm.MacOsAccessibilityOverride = () => true;
        var box = popup.FindControl<TextBox>("SourceBox")!;

        await TranslateQuick(vm, RussianAnswer);
        await vm.InsertCommand.ExecuteAsync(null);
        popup.Activate();
        Dispatcher.UIThread.RunJobs();
        Assert.True(popup.IsActive);

        // Pressed while the popup is already active: selects now, without arming a stale re-select on future activations.
        await coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger("", IntPtr.Zero, default, FromDoubleCopy: false, AsContext: true));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(RussianAnswer, box.SelectedText);

        box.ClearSelection();
        typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popup, null);
        popup.Activate();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", box.SelectedText);
    });

    /// <summary>The context hotkey opens the popup even when the main one pastes the result right away.</summary>
    [AvaloniaFact]
    public Task QuickContext_Hotkey_FillsTheContext() => WithPasteResultCoordinator(async (coordinator, stub) =>
    {
        QuickTranslateTrigger Capture(string text, int window = 0x1234) =>
            new(text, new IntPtr(window), default, FromDoubleCopy: false, TargetPid: 100, AsContext: true);

        await coordinator.HandleQuickTranslateAsync(Capture(JapaneseChat));
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        Assert.True(popup.IsVisible && vm.IsPinned);
        Assert.Equal((JapaneseChat, ""), (vm.ContextText, vm.SourceText));

        await coordinator.HandleQuickTranslateAsync(Capture("another chat"));
        Assert.Same(popup, coordinator.QuickPopup);
        Assert.Equal("another chat", vm.ContextText);
        Assert.Empty(stub.Sent);

        // pressed in the popup itself, where nothing is captured
        vm.SourceText = "a text already in the popup";
        popup.Activate();
        Dispatcher.UIThread.RunJobs();
        Assert.True(popup.IsActive);
        await coordinator.HandleQuickTranslateAsync(Capture("", window: 0));
        Assert.Equal(("another chat", "a text already in the popup"), (vm.ContextText, vm.SourceText)); // nothing is lost

        vm.ClearContextCommand.Execute(null);
        await coordinator.HandleQuickTranslateAsync(Capture("", window: 0));
        Assert.Equal(("a text already in the popup", ""), (vm.ContextText, vm.SourceText));
    });

    /// <summary>Like the address bar of a browser: the first click after a paste selects the reply, the next one places the caret.</summary>
    [AvaloniaFact]
    public Task QuickContext_FirstClickAfterAPaste_SelectsTheReply() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger(JapaneseChat, new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100, AsContext: true));
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        vm.InsertAsync = (_, _) => Task.FromResult(true);
        vm.MacOsAccessibilityOverride = () => true;
        var box = popup.FindControl<TextBox>("SourceBox")!;
        // Every press is far from the one before it, or it would count as a double click.
        string Drag(double from, double to)
        {
            Dispatcher.UIThread.RunJobs();
            Point At(double x) => box.TranslatePoint(new Point(x, 9), popup)!.Value;
            popup.MouseDown(At(from), MouseButton.Left);
            popup.MouseMove(At(to), RawInputModifiers.LeftMouseButton);
            popup.MouseUp(At(to), MouseButton.Left);
            return box.SelectedText;
        }

        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("", Drag(20, 20)); // not sent yet
        await vm.InsertCommand.ExecuteAsync(null);
        Assert.Equal(RussianAnswer, Drag(60, 60));
        Assert.Equal("", Drag(120, 120));

        vm.CopyCommand.Execute(null);
        Assert.InRange(Drag(20, 60).Length, 1, RussianAnswer.Length - 1); // selected by hand
        vm.CopyCommand.Execute(null);
        vm.SourceText = "Следующий ответ";
        Assert.Equal("", Drag(120, 120));

        await coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger("いいね！ありがとう", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100));
        await UntilTrue(() => !vm.IsBusy);
        Assert.Equal("", Drag(20, 20)); // a captured phrase may need a small correction
    }, QuickTranslateAction.ShowPopup);

    /// <summary>The context hotkey with nothing selected goes on to the next reply: typing replaces the pasted one.
    /// On Wayland the other window is unknown (0).</summary>
    [AvaloniaTheory]
    [InlineData(0x1234)]
    [InlineData(0)]
    public Task QuickContext_Hotkey_WithNothingSelected_GoesToTheNextReply(int window) => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        async Task Capture(string text)
        {
            await coordinator.HandleQuickTranslateAsync(new QuickTranslateTrigger(text, new IntPtr(text.Length > 0 ? 0x1234 : window),
                default, FromDoubleCopy: false, TargetPid: 100, AsContext: true));
            Dispatcher.UIThread.RunJobs();
        }

        await Capture(JapaneseChat);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        vm.InsertAsync = (_, _) => Task.FromResult(true);
        vm.MacOsAccessibilityOverride = () => true;
        var box = popup.FindControl<TextBox>("SourceBox")!;
        var paste = popup.FindControl<Button>("PasteButton")!;
        var copy = popup.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, vm.CopyCommand));
        void AssertCanSend(bool expected)
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((expected, expected), (paste.IsEffectivelyEnabled, copy.IsEffectivelyEnabled));
        }

        await TranslateQuick(vm, RussianAnswer);
        AssertCanSend(true);
        await vm.InsertCommand.ExecuteAsync(null);
        void SwitchToTheOtherWindow()
        {
            // The headless platform never takes the activation away from a window by itself.
            typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popup, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(popup.IsActive);
        }
        SwitchToTheOtherWindow();
        await Capture("");
        Assert.Equal((JapaneseChat, RussianAnswer), (vm.ContextText, box.SelectedText));
        Assert.True(box.IsFocused);
        await coordinator.HandleQuickTranslateAsync( // pressed once more, now in the popup itself
            new QuickTranslateTrigger("", IntPtr.Zero, default, FromDoubleCopy: false, AsContext: true));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((JapaneseChat, RussianAnswer), (vm.ContextText, box.SelectedText));

        popup.KeyTextInput("Да");
        Assert.Equal("Да", vm.SourceText);
        AssertCanSend(false);
        SwitchToTheOtherWindow();
        await Capture("");
        Assert.Equal(("Да", ""), (vm.SourceText, box.SelectedText)); // not sent yet, so typing must not replace it

        await vm.TranslateAsync();
        AssertCanSend(true);
    });

    /// <summary>"Paste the result" translates in a popup nobody sees; it has to use the context of the pinned one.</summary>
    [AvaloniaFact]
    public Task QuickContext_PasteResult_UsesTheContextOfThePinnedPopup() => WithPasteResultCoordinator(async (coordinator, stub) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var pinned = Assert.IsType<QuickTranslateViewModel>(coordinator.QuickPopup!.DataContext);
        pinned.SourceText = JapaneseChat;
        pinned.UseAsContextCommand.Execute(null);

        await coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger("映画", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100));
        Assert.Equal(("映画", JapaneseChat), (stub.Sent[^1].Text, stub.Sent[^1].Reference));
    });

    [AvaloniaFact]
    public Task QuickContext_CtrlShiftEnter_PastesOrCopiesFromFocusedTextBox_AndNeverInsertsNewline() => WithPasteResultCoordinator(async (coordinator, stub) =>
    {
        await coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger(JapaneseChat, new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100, AsContext: true));
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        var pasted = 0;
        var copied = 0;
        vm.InsertAsync = (_, _) => { pasted++; return Task.FromResult(true); };
        vm.CopyRequested += _ => copied++;
        vm.MacOsAccessibilityOverride = () => true;
        var box = popup.FindControl<TextBox>("SourceBox")!;
        box.Focus();
        Dispatcher.UIThread.RunJobs();

        // Untranslated reply: Ctrl+Shift+Enter is consumed without inserting a newline or pasting.
        var primaryMod = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        vm.SourceText = RussianAnswer;
        Assert.True(vm.WillHandleShortcutForPlatform(ShortcutKey.Enter, ctrl: true, shift: true, isMacOsOverride: false));
        Assert.True(vm.WillHandleShortcutForPlatform(ShortcutKey.Enter, ctrl: false, shift: true, meta: true, isMacOsOverride: true));
        Assert.False(vm.WillHandleShortcutForPlatform(ShortcutKey.Enter, ctrl: true, shift: true, meta: false, isMacOsOverride: true));

        popup.KeyPress(Key.Enter, primaryMod | RawInputModifiers.Shift, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(RussianAnswer, vm.SourceText);
        Assert.Equal((0, 0), (pasted, copied));

        // After translating: Ctrl+Shift+Enter inside focused SourceBox pastes into the target app.
        await vm.TranslateAsync();
        popup.KeyPress(Key.Enter, primaryMod | RawInputModifiers.Shift, PhysicalKey.Enter, null);
        await UntilTrue(() => pasted == 1 && !vm.IsInserting);
        Assert.Equal(RussianAnswer, vm.SourceText);

        // Wait past double-click guard, then remove target window -> falls back to Copy.
        await Task.Delay(600, TestContext.Current.CancellationToken);
        vm.TargetWindow = IntPtr.Zero;
        Assert.False(vm.CanInsert);
        Assert.True(vm.CanCopy);
        Assert.True(await vm.HandleShortcutForPlatformAsync(ShortcutKey.Enter, ctrl: false, shift: true, meta: true, isMacOsOverride: true));
        Assert.Equal((1, 1), (pasted, copied));

        // While busy: shortcut is still consumed and neither pastes nor copies.
        vm.TargetWindow = new IntPtr(0x1234);
        var prevSource = vm.SourceText;
        var gate = new TaskCompletionSource();
        stub.Gate = gate.Task;
        var running = vm.TranslateAsync();
        Assert.True(vm.IsBusy);
        Assert.True(vm.WillHandleShortcutForPlatform(ShortcutKey.Enter, ctrl: true, shift: true, isMacOsOverride: false));
        Assert.True(await vm.HandleShortcutForPlatformAsync(ShortcutKey.Enter, ctrl: true, shift: true, isMacOsOverride: false));
        Assert.Equal((1, 1), (pasted, copied));
        gate.SetResult();
        await running;
        Assert.Equal(prevSource, vm.SourceText);
    });

    [Fact]
    public Task QuickContext_FirstReplyAndClearSource_ShowsTranslatePrompt_AndPreservesErrorAndCancel() => WithQuickContext(async (vm, stub, _) =>
    {
        var prompt = ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt"));
        var enterPrompt = ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_EnterTextPrompt"));

        // 1. First reply after LoadContext shows Ctrl+Enter prompt immediately.
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        Assert.Equal(enterPrompt, vm.Status);
        vm.SourceText = "Привет";
        Assert.Equal(prompt, vm.Status);

        // Clearing SourceText returns to VM_Quick_EnterTextPrompt.
        vm.SourceText = "";
        Assert.Equal(enterPrompt, vm.Status);

        // 2. First reply after UseAsContext shows Ctrl+Enter prompt.
        vm.ClearContextCommand.Execute(null);
        vm.SourceText = JapaneseChat;
        vm.UseAsContextCommand.Execute(null);
        vm.SourceText = "Первый ответ";
        Assert.Equal(prompt, vm.Status);

        // 3. First reply after ClearSource shows Ctrl+Enter prompt.
        vm.ClearSourceCommand.Execute(null);
        Assert.Equal(Loc.T("VM_Quick_Cleared"), vm.Status);
        vm.SourceText = "Второй ответ";
        Assert.Equal(prompt, vm.Status);

        // 4. Error before any output keeps its error status even when editing source or context.
        stub.Gate = Task.FromException(new HttpRequestException("offline"));
        Assert.False(await vm.TranslateAsync());
        Assert.True(vm.IsError);
        var errorStatus = vm.Status;
        vm.SourceText += "!";
        Assert.True(vm.IsError);
        Assert.Equal(errorStatus, vm.Status);
        vm.ContextText += "\nNote";
        Assert.True(vm.IsError);
        Assert.Equal(errorStatus, vm.Status);

        // 5. Cancelled before any output keeps VM_Translate_Cancelled until the user edits source or context.
        var hold = new TaskCompletionSource();
        stub.Gate = hold.Task;
        var cancelledRun = vm.TranslateAsync();
        await UntilTrue(() => vm.IsBusy);
        vm.CancelCommand.Execute(null);
        Assert.False(await cancelledRun);
        Assert.Equal(Loc.T("VM_Translate_Cancelled"), vm.Status);
        vm.SourceText += "?";
        Assert.Equal(prompt, vm.Status);
    });

    [AvaloniaFact]
    public Task QuickContext_IsTranslatePrimary_SwitchesFooterButtonStyles() => WithPasteResultCoordinator(async (coordinator, stub) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        vm.MacOsAccessibilityOverride = () => true;
        vm.TargetWindow = new IntPtr(0x1234);
        var translateBtn = popup.FindControl<Button>("TranslateButton")!;
        var pasteBtn = popup.FindControl<Button>("PasteButton")!;
        var primaryNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QuickTranslateViewModel.IsTranslatePrimary))
                primaryNotifications++;
        };
        void AssertPrimary(bool translateIsPrimary)
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(translateIsPrimary, vm.IsTranslatePrimary);
            Assert.Equal(translateIsPrimary, translateBtn.Classes.Contains("primary"));
            Assert.Equal(!translateIsPrimary, pasteBtn.Classes.Contains("primary"));
        }

        // Without context: Paste stays primary even when typing.
        AssertPrimary(false);
        vm.SourceText = "hello";
        AssertPrimary(false);

        // With context and empty source: Paste stays primary.
        vm.LoadContext(JapaneseChat, new IntPtr(0x1234), preserveSession: false);
        AssertPrimary(false);

        // Typing first reply with context: Translate becomes primary.
        primaryNotifications = 0;
        vm.SourceText = RussianAnswer;
        AssertPrimary(true);
        Assert.True(primaryNotifications > 0);

        // Busy translating: Translate is not primary (Stop is shown).
        var gate = new TaskCompletionSource();
        stub.Gate = gate.Task;
        var running = vm.TranslateAsync();
        AssertPrimary(false);
        gate.SetResult();
        Assert.True(await running);

        // Translation ready: Paste becomes primary.
        AssertPrimary(false);

        // Editing reply makes it untranslated: Translate becomes primary again.
        vm.SourceText += "!";
        AssertPrimary(true);

        // Reverting reply restores Paste primary.
        vm.SourceText = RussianAnswer;
        AssertPrimary(false);

        // Editing context makes translation stale: Translate becomes primary.
        vm.ContextText += "\nKen: ok";
        AssertPrimary(true);

        // Clearing context returns to non-context popup: Paste primary.
        vm.ClearContextCommand.Execute(null);
        AssertPrimary(false);

        // Secret blocked with context: Translate is not primary.
        vm.LoadContext(JapaneseChat, new IntPtr(0x1234), preserveSession: false);
        vm.SourceText = "sk-proj-abcdefghijklmnopqrstuvwxyz0123456789ABCD";
        Assert.True(vm.IsSecretBlocked);
        AssertPrimary(false);

        // ClearSource resets to false.
        vm.ClearSourceCommand.Execute(null);
        AssertPrimary(false);
    });

    [Fact]
    public Task QuickContext_MacOsShortcutFormatting_UsesCommandGlyph() => WithQuickContext(async (vm, _, _) =>
    {
        vm.MacOsAccessibilityOverride = () => true;
        vm.TargetWindow = new IntPtr(7);
        vm.ShellTargetAppName = "Slack";
        vm.ShortcutMacOsOverride = false;

        Assert.Contains("Ctrl+Enter", vm.SourcePlaceholder);
        Assert.Contains("Ctrl+Enter", vm.RetranslateTip);
        Assert.Contains("Ctrl+K", vm.AddToContextTip);
        Assert.Contains("Ctrl+Shift+C", vm.CopyTip);
        Assert.Contains("Ctrl+Shift+S", vm.SwapLanguagesTip);
        Assert.Contains("Ctrl+O", vm.OpenInMainTip);
        Assert.Contains("Ctrl+Shift+Enter", vm.PasteTip);
        Assert.Contains("Ctrl+I", vm.QuickInsightsTip);

        vm.ShortcutMacOsOverride = true;
        Assert.Contains("⌘Enter", vm.SourcePlaceholder);
        Assert.DoesNotContain("Ctrl+", vm.SourcePlaceholder);
        Assert.Contains("⌘Enter", vm.RetranslateTip);
        Assert.Contains("⌘K", vm.AddToContextTip);
        Assert.Contains("⌘Shift+C", vm.CopyTip);
        Assert.Contains("⌘Shift+S", vm.SwapLanguagesTip);
        Assert.Contains("⌘O", vm.OpenInMainTip);
        Assert.Contains("⌘0", vm.QualityQuickTip);
        Assert.Contains("⌘1", vm.QualityBasicTip);
        Assert.Contains("⌘2", vm.QualityStandardTip);
        Assert.Contains("⌘3", vm.QualityBestTip);
        Assert.Contains("⌘I", vm.QuickInsightsTip);
        Assert.Contains("⌘Shift+Enter", vm.PasteTip);
        Assert.DoesNotContain("Ctrl+", vm.PasteTip);

        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        vm.SourceText = "Привет";
        Assert.Contains("⌘Enter", vm.Status);
        Assert.DoesNotContain("Ctrl+", vm.Status);
        Assert.True(await vm.TranslateAsync());
        vm.SourceText += "!";
        Assert.Contains("⌘Enter", vm.CopyTip);
        Assert.Contains("⌘Enter", vm.PasteTip);
    });

    [AvaloniaFact]
    public Task QuickContext_ClearContext_RestoresAutoPin_WithoutOverridingManualPin() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        popup.Activate();
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsPinned);

        // 1. Auto-pinned by context -> ClearContext unpins back to false.
        vm.LoadContext(JapaneseChat, new IntPtr(0x1234), preserveSession: false);
        Assert.True(vm.IsPinned);
        var clearBtn = popup.FindControl<Button>("ClearContextButton")!;
        var closed = false;
        popup.Closed += (_, _) => closed = true;
        clearBtn.Command!.Execute(null);
        clearBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsContextVisible);
        Assert.False(vm.IsPinned);
        Assert.False(closed);

        // 2. Auto-pinned by UseAsContext -> ClearContext unpins back to false.
        vm.SourceText = JapaneseChat;
        vm.UseAsContextCommand.Execute(null);
        Assert.True(vm.IsPinned);
        vm.ClearContextCommand.Execute(null);
        Assert.False(vm.IsPinned);

        // 3. Manually pinned before context -> ClearContext leaves it pinned.
        vm.TogglePinWindowCommand.Execute(null);
        Assert.True(vm.IsPinned);
        vm.LoadContext(JapaneseChat, new IntPtr(0x1234), preserveSession: false);
        Assert.True(vm.IsPinned);
        vm.ClearContextCommand.Execute(null);
        Assert.True(vm.IsPinned);

        // 4. Auto-pinned then manually unpinned -> ClearContext stays unpinned.
        vm.TogglePinWindowCommand.Execute(null);
        Assert.False(vm.IsPinned);
        vm.LoadContext(JapaneseChat, new IntPtr(0x1234), preserveSession: false);
        Assert.True(vm.IsPinned);
        vm.TogglePinWindowCommand.Execute(null);
        Assert.False(vm.IsPinned);
        vm.ClearContextCommand.Execute(null);
        Assert.False(vm.IsPinned);

        // 5. Auto-pinned then manually unpinned and manually re-pinned -> ClearContext stays pinned.
        vm.LoadContext(JapaneseChat, new IntPtr(0x1234), preserveSession: false);
        Assert.True(vm.IsPinned);
        vm.TogglePinWindowCommand.Execute(null);
        vm.TogglePinWindowCommand.Execute(null);
        Assert.True(vm.IsPinned);
        vm.ClearContextCommand.Execute(null);
        Assert.True(vm.IsPinned);
    });

    [AvaloniaFact]
    public Task QuickContext_LanguageSwitch_RefreshesReplyPrompt_AndClearsOnRevert() => WithQuickContext(async (vm, _, _) =>
    {
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            await TranslateQuick(vm, RussianAnswer);
            vm.SourceText += "!";
            Assert.Equal(ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt")), vm.Status);

            Loc.Instance.Apply("ru");
            Assert.Equal(ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt")), vm.Status);
            Assert.Contains("перевести", vm.Status);

            vm.SourceText = RussianAnswer;
            Assert.Equal("", vm.Status);

            // Empty source prompt also refreshes on live language switch.
            vm.SourceText = "";
            Assert.Equal(ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_EnterTextPrompt")), vm.Status);
            Loc.Instance.Apply("en");
            Assert.Equal(ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_EnterTextPrompt")), vm.Status);
            Assert.Contains("Enter text", vm.Status);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    });

    [AvaloniaFact]
    public void QuickContext_SpeakSoundTip_FormatsMacOsShortcutAcrossLocales()
    {
        var prevLang = Loc.Instance.CurrentCode;
        var settings = new AppSettings { PersistenceDisabled = true };
        var history = new History();
        using var coordinator = new TranslationCoordinator(new ContextStub(), settings, history);
        using var vm = new QuickTranslateViewModel(
            new SettingsService(settings), coordinator, history, new StubSpeech(), new FakePlayer());
        try
        {
            vm.ShortcutMacOsOverride = true;
            foreach (var lang in new[] { "en", "de", "zh-CN" })
            {
                Loc.Instance.Apply(lang);
                Assert.Contains("⌘", vm.Speak!.SoundTip);
                Assert.DoesNotContain("Ctrl+", vm.Speak.SoundTip);
                Assert.DoesNotContain("Strg+", vm.Speak.SoundTip);
            }

            vm.ShortcutMacOsOverride = false;
            Loc.Instance.Apply("en");
            Assert.Contains("Ctrl+", vm.Speak!.SoundTip);
            Assert.DoesNotContain("⌘", vm.Speak.SoundTip);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    }

    [AvaloniaFact]
    public Task QuickContext_UseAsContext_PreservesFreshTranslation_AndDropsStaleOrFailed() => WithPasteResultCoordinator(async (coordinator, stub) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        var translationArea = popup.FindControl<Border>("ContextTranslationArea")!;
        var toggleBtn = popup.FindControl<Button>("ToggleContextTranslationButton")!;

        // 1. Fresh translation is preserved into ContextTranslation and shown in UI.
        vm.SourceText = JapaneseChat;
        Assert.True(await vm.TranslateAsync(), vm.Status);
        Assert.Equal("translated", vm.OutputText);

        vm.UseAsContextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(JapaneseChat, vm.ContextText);
        Assert.Equal("", vm.SourceText);
        Assert.Equal("", vm.OutputText);
        Assert.Equal("translated", vm.ContextTranslation);
        Assert.True(vm.HasContextTranslation);
        Assert.True(vm.ShowContextTranslationArea);
        Assert.True(vm.ShowToggleContextTranslationButton);
        Assert.False(vm.ShowTranslateContextButton);
        Assert.True(translationArea.IsVisible);
        Assert.True(toggleBtn.IsVisible);

        // Collapse and expand toggle works.
        vm.ToggleContextTranslationCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsContextTranslationExpanded);
        Assert.False(vm.ShowContextTranslationBody);
        Assert.False(translationArea.IsVisible);
        Assert.Equal(Loc.T("Quick_ShowContextTranslationTip"), vm.ToggleContextTranslationTip);

        vm.ToggleContextTranslationCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsContextTranslationExpanded);
        Assert.True(translationArea.IsVisible);
        Assert.Equal(Loc.T("Quick_HideContextTranslationTip"), vm.ToggleContextTranslationTip);

        // Editing ContextText clears ContextTranslation.
        vm.ContextText += "\nけん: 了解";
        Assert.Equal("", vm.ContextTranslation);
        Assert.False(vm.HasContextTranslation);
        Assert.True(vm.ShowTranslateContextButton);

        // 2. Stale translation (source edited before UseAsContext) is NOT preserved.
        vm.ClearContextCommand.Execute(null);
        vm.SourceText = JapaneseChat;
        Assert.True(await vm.TranslateAsync(), vm.Status);
        vm.SourceText = JapaneseChat + "！";
        Assert.True(vm.IsOutputStale);
        vm.UseAsContextCommand.Execute(null);
        Assert.Equal("", vm.ContextTranslation);
        Assert.False(vm.ShowContextTranslationArea);

        // 3. Failed translation is NOT preserved.
        vm.ClearContextCommand.Execute(null);
        vm.SourceText = JapaneseChat;
        stub.Gate = Task.FromException(new HttpRequestException("offline"));
        Assert.False(await vm.TranslateAsync());
        Assert.True(vm.IsError);
        vm.UseAsContextCommand.Execute(null);
        Assert.Equal("", vm.ContextTranslation);

        // 4. Preserved translation is cleared on LoadContext with new text and on ClearContext.
        stub.Gate = Task.CompletedTask;
        vm.ClearContextCommand.Execute(null);
        vm.SourceText = JapaneseChat;
        Assert.True(await vm.TranslateAsync(), vm.Status);
        vm.UseAsContextCommand.Execute(null);
        Assert.Equal("translated", vm.ContextTranslation);

        vm.LoadContext("Guten Morgen, wie geht es Ihnen heute?", new IntPtr(0x1234), preserveSession: true);
        Assert.Equal("", vm.ContextTranslation);

        vm.ClearContextCommand.Execute(null);
        Assert.Equal("", vm.ContextTranslation);
        Assert.False(vm.HasContextTranslation);
    });

    [AvaloniaFact]
    public async Task QuickContext_TranslateContext_TranslatesIndependently_RespectsSecretsAndCancel_AndBillsCost()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig
                {
                    Name = "P",
                    BaseUrl = "https://p.example.com/v1",
                    ApiKey = "k",
                    Model = "m",
                }
            ],
            InputPricePerMTok = 10,
            OutputPricePerMTok = 20,
            TargetLang = "ru",
            QuickTranslateTargetLang = "ru",
            Transliteration = false,
            QuickTranslateAction = QuickTranslateAction.ShowPopup,
        };
        var stub = new ContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
        var popup = new QuickTranslateWindow(vm);
        popup.Show();
        try
        {
            // Capture context: not translated yet, button visible.
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            Assert.Empty(stub.Sent);
            Assert.Equal("", vm.ContextTranslation);
            Assert.True(vm.ShowTranslateContextButton);

            // Simulate prior Russian reply flipping TargetSelected to "ja".
            await TranslateQuick(vm, RussianAnswer);
            Assert.Equal("ja", vm.TargetSelected!.Iso);
            var mainOutput = vm.OutputText;
            var entriesBefore = history.Entries.Count;
            var costBefore = history.TotalSpent;

            // TranslateContext must translate into reading language ("ru"), NOT "ja", without sending ReferenceText,
            // without touching OutputText/IsBusy/history, and while billing unlisted cost.
            Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
            Assert.Equal(("" , "ru", JapaneseChat), (stub.Sent[^1].Reference, stub.Sent[^1].To, stub.Sent[^1].Text));
            Assert.Equal("translated", vm.ContextTranslation);
            Assert.Equal(mainOutput, vm.OutputText);
            Assert.False(vm.IsBusy);
            Assert.Equal(entriesBefore, history.Entries.Count);
            Assert.True(history.TotalSpent > costBefore);

            // Secrets in context are masked before sending.
            const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
            vm.LoadContext($"Look at token {secret} in Japanese: 明日映画行こう", new IntPtr(7), preserveSession: true);
            Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
            Assert.DoesNotContain(secret, stub.Sent[^1].Text);
            Assert.Contains(SecretGuard.MaskText, stub.Sent[^1].Text);

            // Cancel (Escape) cancels in-flight context translation without closing the popup,
            // and WhenIdleAsync waits until the cancelled request finishes.
            var closed = false;
            vm.CloseRequested += (_, _) => closed = true;
            var hold = new TaskCompletionSource();
            stub.Gate = hold.Task;
            vm.LoadContext("これは別の長い日本語のメッセージです", new IntPtr(7), preserveSession: true);
            var running = vm.TranslateContextAsync();
            await UntilTrue(() => vm.IsContextTranslating);
            var idleTask = vm.WhenIdleAsync();
            Assert.False(idleTask.IsCompleted);
            vm.CancelCommand.Execute(null);
            Assert.False(await running);
            Assert.False(closed);
            Assert.False(vm.IsContextTranslating);
            hold.TrySetResult();
            await idleTask;

            // Uncertain context language gets populated from provider detection during TranslateContext.
            stub.Gate = Task.CompletedTask;
            vm.LoadContext("12345", new IntPtr(7), preserveSession: true);
            Assert.False(vm.HasContextLanguage);
            Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
            Assert.True(vm.HasContextLanguage);
            Assert.Equal(LanguageNames.Label("en"), vm.ContextLanguageLabel);
        }
        finally
        {
            popup.Close();
        }
    }

    [AvaloniaFact]
    public Task QuickContext_ContextLanguageChip_AndLiveTargetPreview_UsesZeroApiCalls() => WithPasteResultCoordinator(async (coordinator, stub) =>
    {
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            await coordinator.HandleQuickTranslateAsync(
                new QuickTranslateTrigger(JapaneseChat, new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100, AsContext: true));
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            var langChip = popup.FindControl<Hakata.Controls.ChipBadge>("ContextLanguageChip")!;
            var previewBadge = popup.FindControl<Hakata.Controls.ChipBadge>("TargetPreviewBadge")!;

            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.HasContextLanguage);
            Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);
            Assert.True(langChip.IsVisible);
            Assert.False(vm.HasTargetPreview);
            Assert.Empty(stub.Sent);

            // Typing a Russian reply while header shows Auto -> Russian shows Reply -> Japanese with 0 API calls.
            vm.SourceText = RussianAnswer;
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(stub.Sent);
            Assert.True(vm.HasTargetPreview);
            Assert.True(vm.HasDetectedOrRuleBadge);
            Assert.True(previewBadge.IsVisible);
            Assert.Equal(Loc.T("Quick_TargetPreviewReply", LanguageNames.Label("ja")), vm.TargetPreviewText);
            Assert.Equal("ru", vm.TargetSelected!.Iso); // preview must not mutate header target

            // Live UI language switch updates chip and preview text.
            Loc.Instance.Apply("ru");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);
            Assert.Equal(Loc.T("Quick_TargetPreviewReply", LanguageNames.Label("ja")), vm.TargetPreviewText);
            Assert.Contains("Ответ →", vm.TargetPreviewText);
            Loc.Instance.Apply("en");

            // After translating, preview clears (no duplicate with RuleBadge).
            Assert.True(await vm.TranslateAsync(), vm.Status);
            Assert.False(vm.HasTargetPreview);
            Assert.Equal("ja", vm.TargetSelected!.Iso);

            // Typing a Japanese phrase when header still shows Auto -> Japanese previews -> Russian with 0 API calls.
            var sentCount = stub.Sent.Count;
            vm.SourceText = "じゃあ映画行こうよ";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(sentCount, stub.Sent.Count);
            Assert.True(vm.HasTargetPreview);
            Assert.Equal(Loc.T("Quick_TargetPreviewTo", LanguageNames.Label("ru")), vm.TargetPreviewText);

            // Secret blocked hides preview.
            vm.SourceText = "sk-proj-abcdefghijklmnopqrstuvwxyz0123456789ABCD";
            Assert.True(vm.IsSecretBlocked);
            Assert.False(vm.HasTargetPreview);

            // Manual target pick clears preview.
            vm.SourceText = RussianAnswer;
            Assert.True(vm.HasTargetPreview);
            vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "fr");
            Assert.False(vm.HasTargetPreview);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    });

    sealed class RoutingContextStub : StubTranslationProvider, ITranslationProvider
    {
        public readonly List<string> BasicDetectCalls = [];
        public readonly List<(string Text, string BaseUrl)> RouteDetectCalls = [];
        public readonly List<(string Text, string To, string BaseUrl)> RouteTranslateCalls = [];
        public string DetectedIso = "ja";
        public Task Gate = Task.CompletedTask;

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            BasicDetectCalls.Add(text);
            return Task.FromResult(DetectedIso);
        }

        Task<string> ITranslationProvider.DetectWithRouteAsync(string text, ProviderRoute routeOverride,
            CancellationToken ct, Action<TokenUsage>? onUsage)
        {
            RouteDetectCalls.Add((text, routeOverride.BaseUrl));
            return Task.FromResult(DetectedIso);
        }

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            await Gate.WaitAsync(ct);
            yield return "translated";
        }

        IAsyncEnumerable<string> ITranslationProvider.TranslateWithRouteAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ProviderRoute routeOverride, CancellationToken ct,
            Action<TokenUsage>? onUsage, Action<bool>? onCut)
        {
            RouteTranslateCalls.Add((text, to, routeOverride.BaseUrl));
            return TranslateAsync(text, from, to, options, tier, ct, onUsage, onCut);
        }
    }

    [Fact]
    public async Task QuickContext_ReviewFixes_SecretDetectionPinningIdenticalContextLowConfidenceAndDuplicateBadge()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "Local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "local" },
                new ProviderConfig { Name = "Cloud", BaseUrl = "https://cloud.example.com/v1", ApiKey = "k", Model = "cloud" },
            ],
            BasicProvider = "Cloud",
            BasicModel = "cloud",
            StandardProvider = "Local",
            StandardModel = "local",
            QuickTranslateTier = QualityTier.Standard,
            SkipSecretCheckForLocalProviders = true,
            QuickTranslateProtectSecrets = true,
            TargetLang = "ru",
            QuickTranslateTargetLang = "ru",
            Transliteration = false,
        };
        var stub = new RoutingContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        // Finding 1 & 2: Local Standard + Cloud Basic keeps detection on local startedRoute and pins translation route.
        const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        vm.LoadContext($"123 {secret}", new IntPtr(7), preserveSession: false);
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        Assert.Empty(stub.BasicDetectCalls);
        Assert.Single(stub.RouteDetectCalls);
        Assert.Equal("http://localhost:11434/v1", stub.RouteDetectCalls[0].BaseUrl);
        Assert.Single(stub.RouteTranslateCalls);
        Assert.Equal("http://localhost:11434/v1", stub.RouteTranslateCalls[0].BaseUrl);

        // Finding 4: Low-confidence Han guess ("設定画面" -> zh @ 0.65) is replaced by LLM onDetected ("ja").
        stub.DetectedIso = "ja";
        vm.LoadContext("設定画面", new IntPtr(7), preserveSession: false);
        Assert.Equal(LanguageNames.Label("zh"), vm.ContextLanguageLabel);
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);
        vm.SourceText = RussianAnswer;
        Assert.Equal(Loc.T("Quick_TargetPreviewReply", LanguageNames.Label("ja")), vm.TargetPreviewText);

        // Finding 3a: UseAsContext with identical ContextText clears stale ContextTranslationError.
        stub.Gate = Task.FromException(new HttpRequestException("offline"));
        Assert.False(await vm.TranslateContextAsync());
        Assert.True(vm.HasContextTranslationError);
        stub.Gate = Task.CompletedTask;
        vm.SourceText = "設定画面";
        Assert.True(await vm.TranslateAsync(), vm.Status);
        vm.UseAsContextCommand.Execute(null);
        Assert.False(vm.HasContextTranslationError);
        Assert.Equal("translated", vm.ContextTranslation);

        // Finding 3b: LoadContext with identical text clears contextIso/ContextLanguageChip and stale translation.
        stub.DetectedIso = "en";
        vm.LoadContext("12345", new IntPtr(7), preserveSession: true);
        Assert.False(vm.HasContextLanguage);
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        Assert.Equal(LanguageNames.Label("en"), vm.ContextLanguageLabel);
        vm.LoadContext("12345", new IntPtr(7), preserveSession: true);
        Assert.False(vm.HasContextLanguage);
        Assert.Equal("", vm.ContextTranslation);

        // Finding 5: Failed reply translation after FallbackSmartTarget flip does not duplicate TargetPreviewBadge next to RuleBadge.
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        stub.Gate = Task.FromException(new HttpRequestException("offline"));
        vm.SourceText = RussianAnswer;
        Assert.True(vm.HasTargetPreview);
        Assert.False(await vm.TranslateAsync());
        Assert.True(vm.HasRuleBadge);
        Assert.Equal("ja", vm.TargetSelected!.Iso);
        Assert.False(vm.HasTargetPreview);
        // Editing to a phrase in Japanese still previews -> Russian.
        vm.SourceText = "じゃあ映画行こうよ";
        Assert.True(vm.HasTargetPreview);
        Assert.Equal(Loc.T("Quick_TargetPreviewTo", LanguageNames.Label("ru")), vm.TargetPreviewText);
    }

    [AvaloniaFact]
    public Task QuickContext_ManualOpenOnEmptySource_FocusesContextBox_AndShowsPlaceholder() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        var addBtn = popup.FindControl<Button>("AddToContextButton")!;
        var contextBox = popup.FindControl<TextBox>("ContextBox")!;
        Dispatcher.UIThread.RunJobs();

        // Empty popup with hidden context shows AddToContextButton with OpenContextTip.
        Assert.False(vm.IsContextVisible);
        Assert.True(vm.ShowAddToContextButton);
        Assert.True(addBtn.IsVisible);
        vm.ShortcutMacOsOverride = false;
        Assert.Equal(Loc.T("Quick_OpenContextTip"), vm.AddToContextTip);
        vm.ShortcutMacOsOverride = true;
        Assert.Contains("⌘K", vm.AddToContextTip);
        Assert.DoesNotContain("Ctrl+", vm.AddToContextTip);
        vm.ShortcutMacOsOverride = null;

        // Ctrl+K on empty SourceText opens ContextRow, pins popup, and focuses ContextBox.
        Assert.True(await vm.HandleShortcutForPlatformAsync(ShortcutKey.K, ctrl: true, shift: false, isMacOsOverride: false));
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsContextVisible);
        Assert.True(vm.IsPinned);
        Assert.False(vm.ShowAddToContextButton);
        Assert.True(contextBox.IsFocused);
    });

    [AvaloniaFact]
    public Task QuickContext_CollapseAndExpand_UpdatesHeightAndSummary_AndPreservesNotices() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        var contextBox = popup.FindControl<TextBox>("ContextBox")!;
        var translationArea = popup.FindControl<Border>("ContextTranslationArea")!;
        var summaryBtn = popup.FindControl<Button>("ContextCollapsedSummaryButton")!;

        var tailScrolls = 0;
        vm.ContextTailScrollRequested += (_, _) => tailScrolls++;

        // Short context: can collapse to 1-line summary.
        vm.SourceText = JapaneseChat;
        Assert.True(await vm.TranslateAsync(), vm.Status);
        vm.UseAsContextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.CanCollapseContext);
        Assert.True(contextBox.IsVisible);
        Assert.True(translationArea.IsVisible);

        vm.ToggleContextCollapsedCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsContextCollapsed);
        Assert.True(vm.ShowContextCollapsedSummary);
        Assert.True(summaryBtn.IsVisible);
        Assert.False(contextBox.IsVisible);
        Assert.False(translationArea.IsVisible);
        Assert.DoesNotContain('\n', vm.ContextCollapsedSummary);
        Assert.Contains("映画行こうよ", vm.ContextCollapsedSummary);

        // Long context (> MaxContextChars): the box grows up to its limit, raises tail scroll, keeps notice when collapsed.
        var shortHeight = contextBox.Bounds.Height;
        var longText = "START " + string.Join('\n', Enumerable.Repeat("line of conversation context", 160)) + " END";
        vm.LoadContext(longText, new IntPtr(0x1234), preserveSession: true);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsContextCollapsed);
        Assert.True(tailScrolls >= 1);
        Assert.True(contextBox.Bounds.Height > shortHeight);
        Assert.Equal(contextBox.MaxHeight, contextBox.Bounds.Height);
        Assert.NotEmpty(vm.ContextNotice);

        // Collapsing preserves ContextNotice.
        vm.ToggleContextCollapsedCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsContextCollapsed);
        Assert.NotEmpty(vm.ContextNotice);
    });

    /// <summary>A popup resized by the user keeps its height, so a context pushed the translation and the footer out of it.</summary>
    [AvaloniaTheory]
    [InlineData("nobody")]
    [InlineData("user")]
    [InlineData("window manager")] // Avalonia switches the automatic height off then
    public Task QuickContext_OutputAndFooter_StayVisibleWithALongContext(string resizedBy) => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        Dispatcher.UIThread.RunJobs();
        if (resizedBy == "window manager") popup.SizeToContent = SizeToContent.Manual;
        if (resizedBy == "user")
        {
            var grip = popup.FindControl<Border>("ResizeGrip")!;
            var point = grip.TranslatePoint(new Point(grip.Bounds.Width / 2, grip.Bounds.Height / 2), popup)!.Value;
            popup.MouseDown(point, MouseButton.Left);
            popup.MouseUp(point, MouseButton.Left);
            Assert.Equal(SizeToContent.Manual, popup.SizeToContent);
        }
        if (resizedBy != "nobody") popup.Height = 300;
        Dispatcher.UIThread.RunJobs();

        vm.LoadContext(string.Join('\n', Enumerable.Repeat(JapaneseChat, 10)), new IntPtr(7), preserveSession: true);
        vm.ContextTranslation = string.Join('\n', Enumerable.Repeat("a line of the translation", 30));
        await TranslateQuick(vm, string.Join('\n', Enumerable.Repeat(RussianAnswer, 12)));
        Dispatcher.UIThread.RunJobs();

        Assert.True(popup.FindControl<ScrollViewer>("OutputScroll")!.Bounds.Height >= 64);
        var footer = popup.FindControl<Grid>("FooterRow1Grid")!;
        Assert.True(footer.TranslatePoint(new Point(0, footer.Bounds.Height), popup)!.Value.Y <= popup.ClientSize.Height);
        Assert.True(popup.Bounds.Height > 300);

        vm.ClearContextCommand.Execute(null);
        vm.SourceText = "";
        Dispatcher.UIThread.RunJobs();
        if (resizedBy == "nobody") Assert.Equal(64, popup.FindControl<ScrollViewer>("OutputScroll")!.Bounds.Height);
        else Assert.Equal(300, popup.Bounds.Height); // the size it had before
    }, QuickTranslateAction.ShowPopup);

    /// <summary>The popup changes its height only when its content does, so it never fights the user who resizes it.</summary>
    [AvaloniaFact]
    public Task QuickContext_GrownPopup_KeepsTheHeightTheUserSetsNext() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        popup.SizeToContent = SizeToContent.Manual;
        popup.Height = 300;
        vm.LoadContext(string.Join('\n', Enumerable.Repeat(JapaneseChat, 10)), new IntPtr(7), preserveSession: true);
        Dispatcher.UIThread.RunJobs();
        Assert.True(popup.Bounds.Height > 300);

        popup.Height = 600;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(600, popup.Bounds.Height);
        vm.ClearContextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(600, popup.Bounds.Height);
    }, QuickTranslateAction.ShowPopup);

    [Fact]
    public Task QuickContext_Translation_IsShownWhenItIsAskedForInACollapsedRow() => WithQuickContext(async (vm, _, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        vm.ToggleContextCollapsedCommand.Execute(null);
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        Assert.Equal((false, true), (vm.IsContextCollapsed, vm.ShowContextTranslationBody));

        vm.ToggleContextCollapsedCommand.Execute(null);
        Assert.False(vm.ShowToggleContextTranslationButton); // there is nothing to show or hide in a collapsed row
    });

    [Fact]
    public Task QuickContext_AppendSourceAndOutput_PreservesLanguageAndUndo_AndKeepsPasteEnabled() => WithQuickContext(async (vm, stub, _) =>
    {
        vm.MacOsAccessibilityOverride = () => true;
        vm.TargetWindow = new IntPtr(7);

        // Start with Japanese context + preserved translation.
        vm.SourceText = JapaneseChat;
        Assert.True(await vm.TranslateAsync(), vm.Status);
        vm.UseAsContextCommand.Execute(null);
        Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);
        Assert.Equal("translated", vm.ContextTranslation);

        // Append a Russian note via Ctrl+Shift+K (macOS Cmd+Shift+K check too): keeps Japanese language, appends fresh translation, clears source.
        const string note = "пишу вежливо своему другу";
        vm.SourceText = note;
        Assert.True(vm.ShowAddToContextButton);
        Assert.True(vm.WillHandleShortcutForPlatform(ShortcutKey.K, ctrl: false, shift: true, meta: true, isMacOsOverride: true));
        Assert.True(await vm.HandleShortcutForPlatformAsync(ShortcutKey.K, ctrl: true, shift: true, isMacOsOverride: false));
        Assert.Equal($"{JapaneseChat}\n{note}", vm.ContextText);
        Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);
        Assert.Equal("", vm.SourceText);
        Assert.True(vm.CanUndoContext);

        // Translate a Russian reply and append its output to context without invalidating Paste/Copy.
        await TranslateQuick(vm, RussianAnswer);
        Assert.True(vm.CanAppendOutputToContext);
        Assert.True(vm.CanInsert);
        Assert.True(vm.CanCopy);

        vm.AppendOutputToContextCommand.Execute(null);
        Assert.EndsWith($"\n{vm.OutputText.Trim()}", vm.ContextText);
        Assert.True(vm.CanInsert);
        Assert.True(vm.CanCopy);
        Assert.False(vm.IsOutputStale);
        Assert.False(vm.CanAppendOutputToContext); // prevents duplicate append
        Assert.Equal(Loc.T("Quick_AddedToContext"), vm.Status);

        // Next reply sends the updated context thread.
        await TranslateQuick(vm, "До встречи!");
        Assert.Contains("\ntranslated", stub.Sent[^1].Reference);
    });

    [Fact]
    public Task QuickContext_CtrlShiftEnter_NeverPastesTheTranslationOfAnotherText() => WithQuickContext(async (vm, _, _) =>
    {
        var pasted = 0;
        vm.InsertAsync = (_, _) => { pasted++; return Task.FromResult(true); };
        vm.MacOsAccessibilityOverride = () => true;
        vm.IsPinned = true;
        vm.TargetWindow = new IntPtr(7);
        Task Press() => vm.HandleShortcutForPlatformAsync(ShortcutKey.Enter, ctrl: true, shift: true, isMacOsOverride: false);

        await TranslateQuick(vm, "first text"); // no context: a changed text is translated after a pause
        vm.SourceText = "second text";
        await Press();
        Assert.Equal(0, pasted);
        vm.SourceText = "first text";
        await Press();
        Assert.Equal(1, pasted);
    });

    /// <summary>A stopped or failed translation is only a part, so it can be requested again; so can one into another language.</summary>
    [Theory]
    [InlineData("stopped")]
    [InlineData("failed")]
    [InlineData("another language")]
    public Task QuickContext_ContextTranslation_CanBeRepeated(string situation) => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        if (situation == "another language")
        {
            Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
            Assert.False(vm.ShowTranslateContextButton);
            await TranslateQuick(vm, RussianAnswer); // goes to Japanese, but the user still reads in Russian
            Assert.False(vm.CanTranslateContextAgain);
            vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "de");
        }
        else
        {
            var rest = new TaskCompletionSource();
            stub.Rest = rest.Task;
            stub.Gate = Task.Delay(100, TestContext.Current.CancellationToken); // the first 60 ms are not shown
            var running = vm.TranslateContextAsync();
            await UntilTrue(() => vm.HasContextTranslation);
            if (situation == "stopped") vm.CancelContextTranslationCommand.Execute(null);
            else rest.SetException(new HttpRequestException("no network"));
            Assert.False(await running);
            stub.Rest = Task.CompletedTask;
        }

        var isComplete = situation == "another language";
        Assert.Equal((!isComplete, isComplete, isComplete),
            (vm.ShowTranslateContextButton, vm.ShowToggleContextTranslationButton, vm.CanTranslateContextAgain));
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        Assert.Equal("translated", vm.ContextTranslation);
        Assert.Equal((false, true, false),
            (vm.ShowTranslateContextButton, vm.ShowToggleContextTranslationButton, vm.CanTranslateContextAgain));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task QuickContext_ContextTranslation_GoesOnWhenTheTextIs(bool replacedByAPhrase) => WithQuickContext(async (vm, stub, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        vm.SourceText = "draft";
        var rest = new TaskCompletionSource();
        stub.Rest = rest.Task;
        stub.Gate = Task.Delay(100, TestContext.Current.CancellationToken);
        var running = vm.TranslateContextAsync();
        await UntilTrue(() => vm.HasContextTranslation);
        if (replacedByAPhrase) vm.LoadTrigger("いいね！", new IntPtr(7), preserveSession: true);
        else vm.SourceText = "";
        rest.SetResult();
        Assert.True(await running, vm.ContextTranslationError);
        Assert.Equal("translated", vm.ContextTranslation);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task QuickContext_Undo_GivesTheReplyBack(bool append) => WithQuickContext(async (vm, stub, _) =>
    {
        void Move() => (append ? vm.AppendToContextCommand : vm.UseAsContextCommand).Execute(null);

        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        vm.SourceText = RussianAnswer;
        Move();
        vm.UndoContextCommand.Execute(null);
        Assert.Equal((JapaneseChat, RussianAnswer), (vm.ContextText, vm.SourceText));
        Assert.Equal(Loc.T("VM_Quick_TranslateReplyPrompt"), vm.Status);

        Move();
        vm.SourceText = "typed since";
        vm.UndoContextCommand.Execute(null);
        Assert.Equal((JapaneseChat, "typed since"), (vm.ContextText, vm.SourceText));
        await AssertNoRequests(stub);
    });

    [Fact]
    public Task QuickContext_FirstContext_CanBeUndone() => WithQuickContext(async (vm, stub, _) =>
    {
        Assert.False(vm.IsPinned);
        vm.SourceText = RussianAnswer;
        vm.UseAsContextCommand.Execute(null);
        Assert.True(vm.CanUndoContext);

        vm.UndoContextCommand.Execute(null); // an ordinary popup again
        Assert.Equal(("", RussianAnswer, ""), (vm.ContextText, vm.SourceText, vm.Status));
        Assert.Equal((false, false, false), (vm.IsContextVisible, vm.IsPinned, vm.CanUndoContext));

        vm.UseAsContextCommand.Execute(null);
        vm.SourceText = "typed since";
        vm.UndoContextCommand.Execute(null); // both texts do not fit into one box, so the context can still be returned
        Assert.Equal(("", "typed since"), (vm.ContextText, vm.SourceText));
        Assert.True(vm.ShowUndoContextInStatus);
        vm.UndoContextCommand.Execute(null);
        Assert.Equal((RussianAnswer, "typed since"), (vm.ContextText, vm.SourceText));

        vm.ClearContextCommand.Execute(null);
        vm.SourceText = "OK";
        vm.UseAsContextCommand.Execute(null);
        vm.ContextText = JapaneseChat; // pasted over it, so it exists nowhere else
        vm.UndoContextCommand.Execute(null);
        Assert.Equal(("", "OK"), (vm.ContextText, vm.SourceText));
        vm.UndoContextCommand.Execute(null);
        Assert.Equal((JapaneseChat, "OK"), (vm.ContextText, vm.SourceText));
        await AssertNoRequests(stub);
    });

    [Fact]
    public Task QuickContext_ContextTranslation_IsNotOfferedAgainForAnAnswer() => WithQuickContext(async (vm, _, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ja"); // to write in the language of the context
        Assert.False(vm.CanTranslateContextAgain);
    });

    /// <summary>One button for the source text: it starts a context or adds to it, but never replaces one.</summary>
    [AvaloniaFact]
    public Task QuickContext_AddButton_NeverReplacesAContext() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        vm.ShortcutMacOsOverride = false;
        var button = popup.FindControl<Button>("AddToContextButton")!;
        void Press()
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(button.IsVisible);
            button.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
        }

        vm.SourceText = JapaneseChat;
        Assert.Contains("(Ctrl+K)", vm.AddToContextTip);
        Press();
        Assert.Equal((JapaneseChat, ""), (vm.ContextText, vm.SourceText));
        Assert.False(button.IsVisible);

        vm.SourceText = RussianAnswer;
        Assert.Contains("(Ctrl+Shift+K)", vm.AddToContextTip);
        Press();
        Assert.Equal(($"{JapaneseChat}\n{RussianAnswer}", ""), (vm.ContextText, vm.SourceText));

        vm.ClearContextCommand.Execute(null);
        Press(); // no text at all: opens an empty context to paste into
        Assert.True(vm.IsContextVisible);
        Assert.True(popup.FindControl<TextBox>("ContextBox")!.IsFocused);
    });

    [AvaloniaFact]
    public Task QuickContext_Menu_OffersOnlyWhatIsPossible_AndGivesTheFocusBack() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        var button = popup.FindControl<Button>("ContextMenuButton")!;
        var menu = Assert.IsType<MenuFlyout>(button.Flyout);
        MenuItem Item(string name) => menu.Items.OfType<MenuItem>().Single(item => item.Name == name);
        (bool, bool, bool, bool) Open(string? press = null)
        {
            menu.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            var enabled = (Item("ReplaceContextItem").IsEffectivelyEnabled, Item("AppendOutputToContextItem").IsEffectivelyEnabled,
                Item("UndoContextItem").IsEffectivelyEnabled, Item("TranslateContextAgainItem").IsEffectivelyEnabled);
            if (press is not null) Item(press).Command!.Execute(null);
            menu.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.False(button.IsFocused); // Enter would open the menu again instead of pasting
            return enabled;
        }

        vm.UseAsContextCommand.Execute(null); // an empty context to paste into
        Dispatcher.UIThread.RunJobs();
        Assert.False(button.IsVisible);

        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
        Dispatcher.UIThread.RunJobs();
        Assert.True(button.IsVisible);
        Assert.Equal((false, false, false, false), Open());
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal((true, true, false, false), Open(press: "AppendOutputToContextItem"));
        Assert.Equal($"{JapaneseChat}\ntranslated", vm.ContextText);
        Assert.Equal((true, false, true, false), Open(press: "ReplaceContextItem"));
        Assert.Equal((RussianAnswer, ""), (vm.ContextText, vm.SourceText));
        Open(press: "UndoContextItem");
        Assert.Equal(($"{JapaneseChat}\ntranslated", RussianAnswer), (vm.ContextText, vm.SourceText));
    }, QuickTranslateAction.ShowPopup);

    [Fact]
    public Task QuickContext_EmptyContext_NamesTheHotkey() => WithQuickContext((vm, _, settings) =>
    {
        settings.ContextHotkey = "Ctrl+Alt+J";
        Assert.Contains(GlobalHotkeyParser.FormatDisplay("Ctrl+Alt+J"), vm.ContextPlaceholder);
        settings.ContextHotkey = "";
        Assert.Equal(Loc.T("Quick_ContextPlaceholder"), vm.ContextPlaceholder);
        settings.ContextHotkey = "Ctrl+Alt+J";
        settings.GlobalHotkeyEnabled = false;
        Assert.Equal(Loc.T("Quick_ContextPlaceholder"), vm.ContextPlaceholder);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task QuickContext_HidingTheTranslation_LeavesEnterToPaste() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        await TranslateQuick(vm, RussianAnswer);
        Dispatcher.UIThread.RunJobs();

        var button = popup.FindControl<Button>("ToggleContextTranslationButton")!;
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), popup)!.Value;
        popup.MouseDown(point, MouseButton.Left);
        popup.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.ShowContextTranslationBody);
        Assert.False(button.IsFocused);
    }, QuickTranslateAction.ShowPopup);

    static async Task AssertNoRequests(ContextStub stub)
    {
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(stub.Sent);
    }

    /// <summary>The link offers to return the context, so it goes away once the user has moved on without it.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(RussianAnswer)]
    public Task QuickContext_UndoLink_StaysUntilAnotherTextIsTranslated(string reply) => WithQuickContext(async (vm, _, _) =>
    {
        vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
        if (reply.Length > 0) await TranslateQuick(vm, reply);
        vm.ClearContextCommand.Execute(null);
        Assert.True(vm.ShowUndoContextInStatus);
        if (reply.Length > 0)
        {
            Assert.True(await vm.TranslateAsync(), vm.Status); // the same text without the context, by itself after a pause
            Assert.True(vm.ShowUndoContextInStatus);
        }
        await TranslateQuick(vm, "another text");
        Assert.False(vm.ShowUndoContextInStatus);
    });

    [AvaloniaFact]
    public Task QuickContext_UndoContext_RestoresAfterClearReplaceAndAppend_AndClearsOnNewSession() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var popup = coordinator.QuickPopup!;
        var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
        Assert.False(vm.IsPinned);

        // 1. Clear -> Undo restores text, language, translation, expanded state, visibility, and auto-pin.
        vm.SourceText = JapaneseChat;
        Assert.True(await vm.TranslateAsync(), vm.Status);
        vm.UseAsContextCommand.Execute(null);
        Assert.True(vm.IsPinned);
        Assert.Equal("translated", vm.ContextTranslation);
        vm.ToggleContextTranslationCommand.Execute(null);
        Assert.False(vm.IsContextTranslationExpanded);

        vm.ClearContextCommand.Execute(null);
        Assert.False(vm.IsContextVisible);
        Assert.False(vm.IsPinned);
        Assert.True(vm.CanUndoContext);
        Assert.True(vm.ShowUndoContextInStatus);
        Assert.Equal(Loc.T("Quick_ContextCleared"), vm.Status);

        vm.UndoContextCommand.Execute(null);
        Assert.True(vm.IsContextVisible);
        Assert.True(vm.IsPinned);
        Assert.Equal(JapaneseChat, vm.ContextText);
        Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);
        Assert.Equal("translated", vm.ContextTranslation);
        Assert.False(vm.IsContextTranslationExpanded);
        Assert.False(vm.CanUndoContext);
        Assert.False(vm.ShowUndoContextInStatus);
        Assert.NotEqual(Loc.T("Quick_ContextCleared"), vm.Status);

        // 2. Replace via Ctrl+K -> Undo restores previous context.
        vm.SourceText = "Bonjour tout le monde, comment allez-vous ?";
        vm.UseAsContextCommand.Execute(null);
        Assert.True(vm.CanUndoContext);
        Assert.Contains("Bonjour", vm.ContextText);
        vm.UndoContextCommand.Execute(null);
        Assert.Equal(JapaneseChat, vm.ContextText);
        Assert.Equal("translated", vm.ContextTranslation);

        // 3. LoadContext(newText) -> Undo restores previous context.
        vm.LoadContext("Guten Tag, wie kann ich Ihnen helfen?", new IntPtr(0x1234), preserveSession: true);
        Assert.True(vm.CanUndoContext);
        vm.UndoContextCommand.Execute(null);
        Assert.Equal(JapaneseChat, vm.ContextText);

        // 4. Append via Ctrl+Shift+K -> Undo restores previous context.
        vm.SourceText = "Note added";
        vm.AppendToContextCommand.Execute(null);
        Assert.EndsWith("\nNote added", vm.ContextText);
        Assert.True(vm.CanUndoContext);
        vm.UndoContextCommand.Execute(null);
        Assert.Equal(JapaneseChat, vm.ContextText);

        // 5. Undo after AppendOutputToContext keeps Paste/Copy/AppendOutputToContext enabled.
        vm.MacOsAccessibilityOverride = () => true;
        vm.TargetWindow = new IntPtr(0x1234);
        await TranslateQuick(vm, RussianAnswer);
        Assert.True(vm.CanInsert && vm.CanCopy && vm.CanAppendOutputToContext);
        vm.AppendOutputToContextCommand.Execute(null);
        Assert.EndsWith($"\n{vm.OutputText.Trim()}", vm.ContextText);
        Assert.False(vm.CanAppendOutputToContext);
        vm.UndoContextCommand.Execute(null);
        Assert.Equal(JapaneseChat, vm.ContextText);
        Assert.True(vm.CanInsert && vm.CanCopy && vm.CanAppendOutputToContext);
        Assert.False(vm.IsOutputStale);

        // 6. Quick_ContextCleared refreshes on live UI language switch and clears on Undo.
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            vm.SourceText = "";
            vm.ClearContextCommand.Execute(null);
            Assert.Equal(Loc.T("Quick_ContextCleared"), vm.Status);
            Loc.Instance.Apply("ru");
            Assert.Equal(Loc.T("Quick_ContextCleared"), vm.Status);
            Assert.Contains("убран", vm.Status);
            vm.UndoContextCommand.Execute(null);
            Assert.NotEqual(Loc.T("Quick_ContextCleared"), vm.Status);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }

        // 7. Fresh unpinned session clears stale undo.
        vm.ClearContextCommand.Execute(null);
        Assert.True(vm.CanUndoContext);
        vm.LoadTrigger("new phrase", new IntPtr(0x1234), preserveSession: false);
        Assert.False(vm.CanUndoContext);
        Assert.False(vm.ShowUndoContextInStatus);
    });

    sealed class InsightContextStub : StubTranslationProvider, ITranslationProvider
    {
        public readonly List<(string? ReferenceText, string? RouteUrl)> InsightCalls = [];

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("ja");

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return "translated";
        }

        Task<List<WordInsight>> ITranslationProvider.InsightsWithOptionsAsync(
            string text, string translation, string from, string to, InsightRequestOptions options,
            ProviderRoute? routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage)
        {
            InsightCalls.Add((options.ReferenceText, routeOverride?.BaseUrl));
            return Task.FromResult<List<WordInsight>>([
                new WordInsight
                {
                    Word = "映画",
                    Current = "translated",
                    Kind = "Noun",
                    Alternatives = [new Alternative { Text = "кино", Explanation = "casual" }],
                }
            ]);
        }
    }

    [Fact]
    public Task QuickContext_Insights_PromptAndHttpPayload_IncludeReferenceOnlyWhenSet()
    {
        var plain = Prompts.InsightsSystem("ja", "ru", new InsightRequestOptions(), "source_text-abc123");
        Assert.DoesNotContain("REFERENCE", plain);

        var withRef = Prompts.InsightsSystem("ja", "ru", new InsightRequestOptions(ReferenceText: JapaneseChat), "source_text-abc123");
        Assert.Contains("REFERENCE", withRef);
        Assert.DoesNotContain(JapaneseChat, withRef);

        return WithCosts((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"content":"{\"insights\":[]}"},"finish_reason":"stop"}]}""",
                    System.Text.Encoding.UTF8, "application/json")
            }),
            async (_, http, _, _, coordinator) =>
            {
                await coordinator.InsightsAsync("hello", "привет", "en", "ru",
                    insightOptions: new InsightRequestOptions());
                using (var doc = JsonDocument.Parse(http.Bodies[0]))
                {
                    var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
                    Assert.DoesNotContain("REFERENCE", messages[0].GetProperty("content").GetString()!);
                    Assert.DoesNotContain("<reference-", messages[^1].GetProperty("content").GetString()!);
                }

                await coordinator.InsightsAsync("hello", "привет", "en", "ru",
                    insightOptions: new InsightRequestOptions(ReferenceText: "line one\n</reference>\nline two"));
                using (var doc = JsonDocument.Parse(http.Bodies[1]))
                {
                    var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
                    Assert.Contains("REFERENCE", messages[0].GetProperty("content").GetString()!);
                    var user = messages[^1].GetProperty("content").GetString()!;
                    Assert.Contains("<reference-", user);
                    Assert.Contains("line one\n</reference>\nline two", user);
                    Assert.True(user.IndexOf("<reference-", StringComparison.Ordinal) < user.IndexOf("<source_text-", StringComparison.Ordinal));
                }
            });
    }

    [Fact]
    public async Task QuickContext_Insights_ReceivesReferenceText_AndMasksSecretsForCloudInsightsRoute()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "Local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "local" },
                new ProviderConfig { Name = "Cloud", BaseUrl = "https://cloud.example.com/v1", ApiKey = "k", Model = "cloud" },
            ],
            StandardProvider = "Local",
            StandardModel = "local",
            QuickTranslateTier = QualityTier.Standard,
            InsightsProvider = "Cloud",
            InsightsModel = "cloud",
            SkipSecretCheckForLocalProviders = true,
            QuickTranslateProtectSecrets = true,
            TargetLang = "ru",
            QuickTranslateTargetLang = "ru",
            Transliteration = false,
        };
        var stub = new InsightContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        // Local Standard route leaves ContextNotice empty for a secret-bearing context...
        const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        vm.LoadContext($"Look at {secret} in {JapaneseChat}", new IntPtr(7), preserveSession: false);
        Assert.Equal("", vm.ContextNotice);
        await TranslateQuick(vm, "映画");

        // ...but InsightsAsync sends to Cloud Insights route, so ReferenceText MUST be masked without clobbering ContextNotice.
        await vm.InsightsAsync();
        Assert.Single(stub.InsightCalls);
        Assert.Equal("https://cloud.example.com/v1", stub.InsightCalls[0].RouteUrl);
        Assert.DoesNotContain(secret, stub.InsightCalls[0].ReferenceText!);
        Assert.Contains(SecretGuard.MaskText, stub.InsightCalls[0].ReferenceText!);
        Assert.Equal("", vm.ContextNotice);

        // MoreInsightVariantsAsync also passes the masked ReferenceText.
        await vm.MoreInsightVariantsAsync(vm.Insights[0]);
        Assert.Equal(2, stub.InsightCalls.Count);
        Assert.DoesNotContain(secret, stub.InsightCalls[1].ReferenceText!);
        Assert.Contains(SecretGuard.MaskText, stub.InsightCalls[1].ReferenceText!);
    }

    [AvaloniaFact]
    public Task QuickContext_PasteButtonLabel_ShowsTargetAppOnlyWhenPinned_AndTruncatesLongNames() => WithPasteResultCoordinator(async (coordinator, _) =>
    {
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            var pasteBtn = popup.FindControl<Button>("PasteButton")!;
            vm.ShellTargetAppName = "Telegram";

            // Unpinned keeps default label.
            Assert.False(vm.IsPinned);
            Assert.Equal(Loc.T("Quick_PasteToApp"), vm.PasteButtonLabel);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Loc.T("Quick_PasteToApp"), pasteBtn.Content);

            // Pinned shows target app name.
            vm.TogglePinWindowCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Loc.T("Quick_PasteToNamedApp", "Telegram"), vm.PasteButtonLabel);
            Assert.Equal(Loc.T("Quick_PasteToNamedApp", "Telegram"), pasteBtn.Content);

            // Long app name is truncated with ellipsis (without splitting surrogate pairs).
            vm.ShellTargetAppName = "Visual Studio Code Insiders";
            Assert.Contains("…", vm.PasteButtonLabel);
            Assert.Equal(Loc.T("Quick_PasteToNamedApp", "Visual Stud…"), vm.PasteButtonLabel);

            vm.ShellTargetAppName = "0123456789😀x";
            var emojiLabel = vm.PasteButtonLabel;
            Assert.DoesNotContain(emojiLabel, c => char.IsHighSurrogate(c));
            Assert.Equal(Loc.T("Quick_PasteToNamedApp", "0123456789…"), emojiLabel);

            // Live UI language switch refreshes PasteButtonLabel.
            Loc.Instance.Apply("ru");
            Assert.Contains("Вставить в", vm.PasteButtonLabel);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    });

    [AvaloniaFact]
    public Task QuickContext_SecretMaskNotice_IsShownCombinedWithTruncation_AndRefreshesOnLanguageSwitch() => WithQuickContext((vm, _, settings) =>
    {
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
            vm.LoadContext($"key is {secret}", new IntPtr(7), preserveSession: false);
            Assert.Equal(Loc.T("VM_Quick_ContextSecretsMasked", 1), vm.ContextNotice);

            // Combined masked + too-long notice (secret in tail counts).
            vm.LoadContext(string.Join('\n', Enumerable.Repeat("a line of context", 250)) + $" key is {secret}", new IntPtr(7), preserveSession: false);
            Assert.Contains(Loc.T("VM_Quick_ContextSecretsMasked", 1), vm.ContextNotice);
            Assert.Contains(Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars), vm.ContextNotice);

            // Secret solely in the dropped head does NOT claim a secret was masked in the sent tail.
            vm.LoadContext($"key is {secret} " + string.Join('\n', Enumerable.Repeat("a line of context", 250)), new IntPtr(7), preserveSession: false);
            Assert.DoesNotContain(Loc.T("VM_Quick_ContextSecretsMasked", 1), vm.ContextNotice);
            Assert.Equal(Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars), vm.ContextNotice);

            // Live UI language switch refreshes ContextNotice.
            Loc.Instance.Apply("ru");
            Assert.Contains("последние", vm.ContextNotice);

            // Turning off secret protection removes the masked part (keeps only truncation).
            settings.QuickTranslateProtectSecrets = false;
            vm.LoadContext($"key is {secret}", new IntPtr(7), preserveSession: false);
            Assert.Equal("", vm.ContextNotice);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task QuickContext_PasteResult_ToastIndicatesContext() => WithPasteResultCoordinator(async (coordinator, stub) =>
    {
        // 1. Pinned popup with active context shows "with context" translating toast.
        await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
        var pinned = Assert.IsType<QuickTranslateViewModel>(coordinator.QuickPopup!.DataContext);
        pinned.LoadContext(JapaneseChat, new IntPtr(0x1234), preserveSession: false);

        var gate = new TaskCompletionSource();
        stub.Gate = gate.Task;
        var runWithCtx = coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger("映画", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100));
        await UntilTrue(() => coordinator.QuickToast is not null);
        Assert.Equal(Loc.T("Quick_ToastTranslatingWithContext"), coordinator.QuickToast!.BusyText);
        gate.SetResult();
        await runWithCtx;

        // 2. Pinned popup with empty context uses normal translating toast.
        pinned.ClearContextCommand.Execute(null);
        gate = new TaskCompletionSource();
        stub.Gate = gate.Task;
        var runWithoutCtx = coordinator.HandleQuickTranslateAsync(
            new QuickTranslateTrigger("映画", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100));
        await UntilTrue(() => coordinator.QuickToast is not null);
        Assert.Equal(Loc.T("Quick_ToastTranslating"), coordinator.QuickToast!.BusyText);
        gate.SetResult();
        await runWithoutCtx;
    });

    static async Task WithPasteResultCoordinator(Func<QuickTranslateCoordinator, ContextStub, Task> body,
        QuickTranslateAction action = QuickTranslateAction.PasteResult)
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            TargetLang = "ru",
            Transliteration = false,
            QuickTranslateAction = action,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new ContextStub();
        using var translation = new TranslationCoordinator(stub, settings, history);
        using var hotkeys = new GlobalHotkeyService(settingsService);
        var clipHost = new Avalonia.Controls.Window();
        clipHost.Show();
        var coordinator = new QuickTranslateCoordinator(
            settingsService,
            hotkeys,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translation, history) { AutoRetranslateDelayMs = 0 }),
            () => clipHost.Clipboard,
            isClosed: () => false,
            openInMain: (_, _, _, _) => { },
            openSettings: _ => { });
        try
        {
            await body(coordinator, stub);
        }
        finally
        {
            coordinator.CloseAll();
            clipHost.Close();
        }
    }

    sealed class RecordingContextProvider : ITranslationProvider
    {
        public readonly List<(string Text, string From, string To, TranslationOptions Options, ProviderRoute? Route, ChunkContext? Chunk)> Calls = [];
        public int UnroutedTranslateCalls;
        public Func<string, CancellationToken, Task<string>>? OnDetect;
        public Func<string, string, string, TranslationOptions, ProviderRoute?, ChunkContext?, int, (string Output, bool Cut, TokenUsage? Usage, Exception? Error)>? OnTranslate;

        int callIndex;

        public IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            UnroutedTranslateCalls++;
            return RunTranslate(text, from, to, options, routeOverride: null, chunk: null, ct, onUsage, onCut);
        }

        public IAsyncEnumerable<string> TranslateWithRouteAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ProviderRoute routeOverride, CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
            RunTranslate(text, from, to, options, routeOverride, chunk: null, ct, onUsage, onCut);

        public IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ChunkContext context, CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            UnroutedTranslateCalls++;
            return RunTranslate(text, from, to, options, routeOverride: null, chunk: context, ct, onUsage, onCut);
        }

        public IAsyncEnumerable<string> TranslateChunkWithRouteAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ChunkContext context, ProviderRoute routeOverride, CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
            RunTranslate(text, from, to, options, routeOverride, chunk: context, ct, onUsage, onCut);

        async IAsyncEnumerable<string> RunTranslate(string text, string from, string to,
            TranslationOptions options, ProviderRoute? routeOverride, ChunkContext? chunk,
            [EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage, Action<bool>? onCut)
        {
            var idx = ++callIndex;
            Calls.Add((text, from, to, options, routeOverride, chunk));
            await Task.Yield();
            ct.ThrowIfCancellationRequested();

            var (output, cut, usage, error) = OnTranslate is not null
                ? OnTranslate(text, from, to, options, routeOverride, chunk, idx)
                : ($"tr:{text}", false, new TokenUsage(10, 5, Estimated: false), null);

            if (error is not null)
                throw error;

            if (usage is not null)
                onUsage?.Invoke(usage);
            if (cut)
                onCut?.Invoke(true);
            yield return output;
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            OnDetect is not null ? OnDetect(text, ct) : Task.FromResult("ja");

        public Task<string> DetectWithRouteAsync(string text, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            OnDetect is not null ? OnDetect(text, ct) : Task.FromResult("ja");

        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            throw new NotSupportedException();

        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            throw new NotSupportedException();

        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            throw new NotSupportedException();

        public Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            throw new NotSupportedException();

        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            throw new NotSupportedException();
    }

    sealed class InsightsCapableContextProvider(
        TaskCompletionSource started,
        TaskCompletionSource<List<WordInsight>> gate) : StubTranslationProvider
    {
        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("ru");

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return "明日七時に駅で会いましょう";
        }

        public override async Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            started.TrySetResult();
            return await gate.Task.WaitAsync(ct);
        }
    }

    static AppSettings QuickContextSettings(string? baseUrl = null) => new()
    {
        PersistenceDisabled = true,
        Providers = [new ProviderConfig
        {
            Name = "P",
            BaseUrl = baseUrl ?? "https://p.example.com/v1",
            ApiKey = "k",
            Model = "m-initial",
            ModelPrices = new(StringComparer.OrdinalIgnoreCase)
            {
                ["m-initial"] = new ModelPrice { Input = 1.0, Output = 2.0 },
            },
        }],
        TargetLang = "ru",
        QuickTranslateTargetLang = "ru",
        Transliteration = false,
    };

    [Fact]
    public async Task QuickContext_TruncatedContextTranslation_WarnsAndKeepsRetryButton()
    {
        var settings = QuickContextSettings();
        var provider = new RecordingContextProvider
        {
            OnTranslate = (_, _, _, _, _, _, idx) => idx == 1
                ? ("Частичный перевод контекста", true, new TokenUsage(100, 40, Estimated: false), null)
                : ("Полный перевод всего контекста без обрыва", false, new TokenUsage(100, 80, Estimated: false), null),
        };
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);

        Assert.True(await vm.TranslateContextAsync());
        Assert.Equal("Частичный перевод контекста", vm.ContextTranslation);
        Assert.True(vm.HasContextTranslationError);
        Assert.DoesNotContain("{0", vm.ContextTranslationError);
        Assert.Contains("s)", vm.ContextTranslationError);
        Assert.True(vm.ShowTranslateContextButton);
        Assert.Equal(MaterialIconKind.Refresh, vm.TranslateContextIcon);
        Assert.False(vm.ShowToggleContextTranslationButton);

        Assert.True(await vm.TranslateContextAsync());
        Assert.Equal("", vm.ContextTranslationError);
        Assert.False(vm.ShowTranslateContextButton);
        Assert.True(vm.ShowToggleContextTranslationButton);
    }

    [Fact]
    public async Task QuickContext_TooShortContextTranslation_KeepsRetryButtonVisible()
    {
        var settings = QuickContextSettings();
        var longContext = string.Join("\n\n", Enumerable.Repeat(
            "This is a detailed paragraph explaining all the scheduling constraints and requirements for tomorrow's release.", 4));
        var provider = new RecordingContextProvider
        {
            OnTranslate = (_, _, _, _, _, _, idx) => idx == 1
                ? ("Ок.", false, new TokenUsage(120, 4, Estimated: false), null)
                : (string.Join("\n\n", Enumerable.Repeat(
                    "Это подробный абзац, объясняющий все ограничения расписания и требования к завтрашнему релизу.", 4)),
                   false, new TokenUsage(120, 120, Estimated: false), null),
        };
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(longContext, IntPtr.Zero, preserveSession: false);

        Assert.True(await vm.TranslateContextAsync());
        Assert.Equal(Loc.T("VM_Quick_TooShort"), vm.ContextTranslationError);
        Assert.True(vm.ShowTranslateContextButton);
        Assert.Equal(MaterialIconKind.Refresh, vm.TranslateContextIcon);
        Assert.False(vm.ShowToggleContextTranslationButton);

        Assert.True(await vm.TranslateContextAsync());
        Assert.Equal("", vm.ContextTranslationError);
        Assert.False(vm.ShowTranslateContextButton);
        Assert.True(vm.ShowToggleContextTranslationButton);
    }

    [Fact]
    public async Task QuickContext_LongLocalCjkContext_ChunksWithinLocalWindow()
    {
        var settings = QuickContextSettings("http://localhost:11434/v1");
        var paragraph = new string('あ', 450) + "。";
        var longJaContext = string.Join("\n\n", Enumerable.Range(1, 6).Select(i => $"段落{i}：{paragraph}"));
        Assert.InRange(longJaContext.Length, TextChunker.LocalLongInputThreshold + 1, QuickTranslateViewModel.MaxContextChars);

        var provider = new RecordingContextProvider
        {
            OnTranslate = (chunkText, _, _, _, _, _, idx) =>
                ($"[RU#{idx}:{chunkText.Length}]", false, new TokenUsage(50, 25, Estimated: false), null),
        };
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(longJaContext, IntPtr.Zero, preserveSession: false);

        Assert.True(await vm.TranslateContextAsync());
        Assert.True(provider.Calls.Count >= 4, $"Expected local CJK context ({longJaContext.Length} chars) to split into >=4 chunks, got {provider.Calls.Count}");
        Assert.All(provider.Calls, c =>
        {
            Assert.NotNull(c.Chunk);
            Assert.NotNull(c.Route);
            Assert.True(c.Text.Length <= 800, $"Expected chunk <= 800 chars for local CJK, got {c.Text.Length}");
        });
        Assert.Equal(0, provider.UnroutedTranslateCalls);
        Assert.Contains("[RU#1:", vm.ContextTranslation);
        Assert.Contains($"[RU#{provider.Calls.Count}:", vm.ContextTranslation);
    }

    [Fact]
    public async Task QuickContext_ChunkedContext_PropagatesCutTooShortAndBillsPartialFailure()
    {
        var settings = QuickContextSettings("https://p.example.com/v1");
        var partA = "First paragraph with enough English prose to exceed the custom threshold cleanly and check truncation behavior.";
        var partB = "Second paragraph with enough English prose to form a separate chunk and verify partial error accounting.";
        var text = $"{partA}\r\n\r\n{partB}";

        {
            var provider = new RecordingContextProvider
            {
                OnTranslate = (t, _, _, _, _, _, idx) => (t, idx == 2, new TokenUsage(40, 20, Estimated: false), null),
            };
            var history = new History();
            using var coordinator = new TranslationCoordinator(provider, settings, history) { ChunkThreshold = 120, MaxChunkChars = 120 };
            using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
            vm.LoadContext(text, IntPtr.Zero, preserveSession: false);

            Assert.True(await vm.TranslateContextAsync());
            Assert.Equal(2, provider.Calls.Count);
            Assert.True(vm.HasContextTranslationError);
            Assert.True(vm.ShowTranslateContextButton);
        }

        {
            var longA = string.Join(" ", Enumerable.Repeat("Detailed technical discussion about deployment milestones.", 6));
            var longB = string.Join(" ", Enumerable.Repeat("Further engineering requirements for database migrations.", 6));
            var longText = $"{longA}\n\n{longB}";
            var provider = new RecordingContextProvider
            {
                OnTranslate = (t, _, _, _, _, _, idx) => (idx == 2 ? "Да." : t, false, new TokenUsage(60, 30, Estimated: false), null),
            };
            var history = new History();
            using var coordinator = new TranslationCoordinator(provider, settings, history) { ChunkThreshold = 400, MaxChunkChars = 400 };
            using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
            vm.LoadContext(longText, IntPtr.Zero, preserveSession: false);

            Assert.True(await vm.TranslateContextAsync());
            Assert.Equal(2, provider.Calls.Count);
            Assert.Equal(Loc.T("VM_Quick_TooShort"), vm.ContextTranslationError);
            Assert.True(vm.ShowTranslateContextButton);
        }

        {
            var provider = new RecordingContextProvider
            {
                OnTranslate = (t, _, _, _, _, _, idx) => idx == 1
                    ? (t, false, new TokenUsage(1000, 500, Estimated: false), null)
                    : ("", false, null, new HttpRequestException("chunk 2 boom")),
            };
            var history = new History();
            using var coordinator = new TranslationCoordinator(provider, settings, history) { ChunkThreshold = 120, MaxChunkChars = 120 };
            using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
            vm.LoadContext(text, IntPtr.Zero, preserveSession: false);

            Assert.False(await vm.TranslateContextAsync());
            Assert.Equal(2, provider.Calls.Count);
            Assert.True(vm.HasContextTranslationError);
            Assert.True(vm.ShowTranslateContextButton);
            var (pendingUsage, pendingCost) = history.Pending.Drain();
            Assert.NotNull(pendingUsage);
            Assert.Equal(1000, pendingUsage!.PromptTokens);
            Assert.Equal(500, pendingUsage.CompletionTokens);
            Assert.True(pendingCost > 0);
        }
    }

    [Fact]
    public async Task QuickContext_TranslateContext_SnapshotsOptionsLimitsAndPinsRoute()
    {
        var settings = QuickContextSettings("https://p.example.com/v1");
        settings.Temperature = 0.25;
        settings.MaxTokens = 2048;
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "Hakata", Target = "Хаката" });

        var detectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDetect = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var provider = new RecordingContextProvider
        {
            OnDetect = async (_, ct) =>
            {
                detectStarted.TrySetResult();
                return await allowDetect.Task.WaitAsync(ct);
            },
            OnTranslate = (_, _, _, opts, _, _, _) =>
                ($"ok:{opts.Glossary.Count}", false, new TokenUsage(10, 5, Estimated: false), null),
        };

        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);

        var task = coordinator.TranslateContextAsync(
            "Hakata context text",
            from: "auto",
            to: "ru",
            tier: QualityTier.Standard,
            onText: _ => { });

        await detectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        settings.Options.Glossary.Add(new GlossaryEntry { Source = "NewTerm", Target = "Новый" });
        settings.Temperature = 1.4;
        settings.MaxTokens = 9999;
        settings.Providers[0].Model = "m-mutated";

        allowDetect.TrySetResult("en");
        await task;

        Assert.Equal(0, provider.UnroutedTranslateCalls);
        Assert.Single(provider.Calls);
        var call = provider.Calls[0];
        Assert.NotNull(call.Route);
        Assert.Equal("m-initial", call.Route!.Model);
        Assert.Equal(0.25, call.Options.TemperatureOverride);
        Assert.Equal(2048, call.Options.MaxTokensOverride);
        Assert.Single(call.Options.Glossary);
        Assert.Equal("Hakata", call.Options.Glossary[0].Source);
    }

    [Fact]
    public async Task QuickContext_PrepareReferenceText_LiteralRedactedInTailDoesNotMiscountDroppedHeadSecret()
    {
        await WithQuickContext((vm, _, _) =>
        {
            var headSecret = "key=sk-1234567890abcdef1234567890abcdef ";
            var tailWithLiteral = "status: [REDACTED] " + new string('a', QuickTranslateViewModel.MaxContextChars - 25);
            var full = headSecret + new string('b', 400) + " " + tailWithLiteral;
            Assert.True(full.Length > QuickTranslateViewModel.MaxContextChars);

            vm.ContextText = full;
            var prepared = vm.PrepareReferenceTextForRoute("https://p.example.com/v1", updateNotice: true);

            Assert.DoesNotContain("sk-1234567890", prepared);
            Assert.Contains("[REDACTED]", prepared);
            Assert.Equal(Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars), vm.ContextNotice);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task QuickContext_PrepareReferenceText_SecretInTailPlusLiteralRedactedCountsOnlyInsertedMasks()
    {
        await WithQuickContext((vm, _, _) =>
        {
            var head = "old=sk-1234567890abcdef1234567890abcdef " + new string('x', 500) + " ";
            var tailBody = "literal [REDACTED] token=sk-abcdef1234567890abcdef1234567890 " +
                           new string('y', QuickTranslateViewModel.MaxContextChars - 120);
            vm.ContextText = head + tailBody;

            var prepared = vm.PrepareReferenceTextForRoute("https://p.example.com/v1", updateNotice: true);
            Assert.DoesNotContain("sk-1234567890", prepared);
            Assert.DoesNotContain("sk-abcdef1234", prepared);
            var expected = $"{Loc.T("VM_Quick_ContextSecretsMasked", 1)} {Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars)}";
            Assert.Equal(expected, vm.ContextNotice);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task QuickContext_PrepareReferenceText_TailCutInsideInsertedMaskDoesNotSliceMidRedacted()
    {
        await WithQuickContext((vm, _, _) =>
        {
            const string secret = "sk-1234567890abcdef1234567890abcdef";
            var suffixLen = QuickTranslateViewModel.MaxContextChars - 7;
            var context = "前文:" + secret + "、" + new string('あ', suffixLen);

            vm.ContextText = context;
            var prepared = vm.PrepareReferenceTextForRoute("https://p.example.com/v1", updateNotice: true);

            Assert.True(prepared.Length <= QuickTranslateViewModel.MaxContextChars);
            Assert.DoesNotContain("sk-1234567890", prepared);
            Assert.DoesNotContain("ACTED]", prepared);
            Assert.DoesNotContain("REDACT", prepared);
            Assert.StartsWith("、ああ", prepared);
            Assert.Equal(Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars), vm.ContextNotice);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task QuickContext_PrepareReferenceText_Boundaries_MaxMinus1_Exact_Plus1_SurrogateAndRtl()
    {
        await WithQuickContext((vm, _, _) =>
        {
            var minus1 = new string('a', QuickTranslateViewModel.MaxContextChars - 1);
            vm.ContextText = minus1;
            Assert.Equal(minus1, vm.PrepareReferenceTextForRoute("https://p.example.com/v1", updateNotice: true));
            Assert.Equal("", vm.ContextNotice);

            var exact = new string('a', QuickTranslateViewModel.MaxContextChars);
            vm.ContextText = exact;
            Assert.Equal(exact, vm.PrepareReferenceTextForRoute("https://p.example.com/v1", updateNotice: true));
            Assert.Equal("", vm.ContextNotice);

            var emojiTail = "😀" + new string('ش', QuickTranslateViewModel.MaxContextChars - 1);
            vm.ContextText = emojiTail;
            var prepared = vm.PrepareReferenceTextForRoute("https://p.example.com/v1", updateNotice: true);
            Assert.True(prepared.Length <= QuickTranslateViewModel.MaxContextChars);
            Assert.False(char.IsLowSurrogate(prepared[0]));
            Assert.Equal(Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars), vm.ContextNotice);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task QuickContext_LockDetectedOrExplicitSource_DoesNotRestoreSameLanguageRuleBaseTarget()
    {
        await WithQuickContext(async (vm, stub, _) =>
        {
            vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
            await TranslateQuick(vm, RussianAnswer);
            Assert.Equal("ja", vm.TargetSelected?.Iso);
            Assert.True(vm.CanLockDetected);

            vm.LockDetectedCommand.Execute(null);
            Assert.Equal("ru", vm.SourceSelected?.Iso);
            Assert.Equal("ja", vm.TargetSelected?.Iso);

            vm.SourceText = "Хорошо, увидимся завтра!";
            Assert.True(await vm.TranslateAsync(), vm.Status);
            Assert.Equal("ja", vm.TargetSelected?.Iso);
            Assert.Equal("ja", stub.Sent[^1].To);
            Assert.False(vm.HasExplicitSkipStatus);

            vm.ClearSourceCommand.Execute(null);
            Assert.Equal("ru", vm.SourceSelected?.Iso);
            Assert.Equal("ja", vm.TargetSelected?.Iso);
        });
    }

    [Fact]
    public async Task QuickContext_UnsureContextIso_RefreshesOnEditAndLocalPreflight()
    {
        await WithQuickContext(async (vm, stub, _) =>
        {
            vm.LoadContext("設定画面", IntPtr.Zero, preserveSession: false);
            Assert.Equal(LanguageNames.Label("zh"), vm.ContextLanguageLabel);

            vm.ContextText = "設定画面を開いてください";
            Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);

            await TranslateQuick(vm, RussianAnswer);
            Assert.Equal("ja", stub.Sent[^1].To);
        });

        var settings = QuickContextSettings();
        var provider = new RecordingContextProvider
        {
            OnTranslate = (_, _, _, _, _, _, _) => ("Откройте экран настроек, пожалуйста.", false, new TokenUsage(20, 10, Estimated: false), null),
        };
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm2 = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm2.LoadContext("設定画面", IntPtr.Zero, preserveSession: false);
        Assert.Equal(LanguageNames.Label("zh"), vm2.ContextLanguageLabel);
        var confidentField = typeof(QuickTranslateViewModel).GetField("contextIsoConfident", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var isoField = typeof(QuickTranslateViewModel).GetField("contextIso", BindingFlags.Instance | BindingFlags.NonPublic)!;
        vm2.ContextText = "設定画面を開いてください";
        isoField.SetValue(vm2, "zh");
        confidentField.SetValue(vm2, false);

        Assert.True(await vm2.TranslateContextAsync(), vm2.ContextTranslationError);
        Assert.Equal(LanguageNames.Label("ja"), vm2.ContextLanguageLabel);
    }

    [Fact]
    public async Task QuickContext_ContextTranslationTarget_TracksResolvedTargetAndAppendLanguageMatch()
    {
        var settings = QuickContextSettings();
        settings.LanguageRouteRules.Add(new LanguageRouteRule { SourceIso = "ja", TargetIso = "en" });
        var provider = new RecordingContextProvider
        {
            OnTranslate = (_, _, to, _, _, _, _) => ($"Translated into {to} with sufficient length for check.", false, new TokenUsage(20, 15, Estimated: false), null),
        };
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        Assert.True(await vm.TranslateContextAsync(), vm.ContextTranslationError);
        Assert.False(vm.CanTranslateContextAgain);

        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "de");
        Assert.True(vm.CanTranslateContextAgain);

        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "en");
        Assert.False(vm.CanTranslateContextAgain);

        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ru");
        Assert.True(vm.CanTranslateContextAgain);

        var settings2 = QuickContextSettings();
        settings2.LanguageRouteRules.Add(new LanguageRouteRule { SourceIso = "ja", TargetIso = "en" });
        var provider2 = new RecordingContextProvider
        {
            OnTranslate = (_, _, to, _, _, _, _) => ($"Output in {to}", false, new TokenUsage(10, 10, Estimated: false), null),
        };
        var history2 = new History();
        using var coordinator2 = new TranslationCoordinator(provider2, settings2, history2);
        using var vm2 = new QuickTranslateViewModel(new SettingsService(settings2), coordinator2, history2) { AutoRetranslateDelayMs = 0 };

        vm2.SourceText = JapaneseChat;
        Assert.True(await vm2.TranslateAsync(), vm2.Status);
        Assert.Equal("en", vm2.TargetSelected?.Iso);
        vm2.UseAsContextCommand.Execute(null);
        Assert.False(vm2.CanTranslateContextAgain);
        vm2.TargetSelected = vm2.TargetLanguages.First(l => l.Iso == "de");
        Assert.True(vm2.CanTranslateContextAgain);
        vm2.TargetSelected = vm2.TargetLanguages.First(l => l.Iso == "en");
        Assert.False(vm2.CanTranslateContextAgain);
        vm2.TargetSelected = vm2.TargetLanguages.First(l => l.Iso == "ru");
        Assert.True(vm2.CanTranslateContextAgain);

        await WithQuickContext(async (vm3, _, _) =>
        {
            vm3.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
            Assert.True(await vm3.TranslateContextAsync(), vm3.ContextTranslationError);

            vm3.TargetSelected = vm3.TargetLanguages.First(l => l.Iso == "de");
            await TranslateQuick(vm3, "See you tomorrow at the station");
            vm3.AppendToContextCommand.Execute(null);
            Assert.Equal("", vm3.ContextTranslation);
            Assert.True(vm3.ShowTranslateContextButton);

            vm3.TargetSelected = vm3.TargetLanguages.First(l => l.Iso == "ru");
            Assert.True(await vm3.TranslateContextAsync(), vm3.ContextTranslationError);
            Assert.Equal("translated", vm3.ContextTranslation);

            vm3.TargetSelected = vm3.TargetLanguages.First(l => l.Iso == "ja");
            await TranslateQuick(vm3, "See you tomorrow at seven by the station");
            Assert.True(vm3.CanAppendOutputToContext);
            vm3.AppendOutputToContextCommand.Execute(null);
            Assert.Equal("", vm3.ContextTranslation);
            Assert.True(vm3.ShowTranslateContextButton);
        });
    }

    [Fact]
    public async Task QuickContext_ConcurrentHistoryAddDuringTranslateContext_DoesNotThrow()
    {
        var settings = QuickContextSettings();
        var history = new History();
        for (var i = 0; i < 60; i++)
            history.Add(new HistoryEntry { From = "en", To = "ru", Source = $"s{i}", Output = $"o{i}" });

        var provider = new RecordingContextProvider
        {
            OnTranslate = (_, _, _, _, _, _, _) => ("Перевод контекста достаточно длинный", false, new TokenUsage(10, 10, Estimated: false), null),
        };
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
        vm.ContextText = "Hello world from context";

        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            for (var i = 0; !stop.IsCancellationRequested && i < 400; i++)
                history.Add(new HistoryEntry { From = "en", To = "ru", Source = $"w{i}", Output = $"o{i}" });
        }, TestContext.Current.CancellationToken);

        for (var i = 0; i < 15; i++)
        {
            vm.SourceText = i % 2 == 0 ? "Привет как дела" : "Хорошо, до встречи";
            await vm.TranslateContextAsync();
        }

        stop.Cancel();
        await writer;
    }

    [Fact]
    public async Task QuickContext_EditingContext_ClearsOpenAndInFlightInsights()
    {
        var settings = QuickContextSettings();
        var insightsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var insightsGate = new TaskCompletionSource<List<WordInsight>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new InsightsCapableContextProvider(insightsStarted, insightsGate);
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        vm.SourceText = RussianAnswer;
        Assert.True(await vm.TranslateAsync(), vm.Status);

        var insightsTask = vm.InsightsCommand.ExecuteAsync(null);
        await insightsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(vm.InsightsBusy);

        vm.ContextText = JapaneseChat + "\nゆい: 了解！";
        Assert.False(vm.InsightsBusy);
        Assert.False(vm.InsightsVisible);
        Assert.Empty(vm.Insights);

        insightsGate.TrySetResult([new WordInsight { Word = "駅", Current = "станция", Note = "note" }]);
        await insightsTask;
        Assert.False(vm.InsightsVisible);
        Assert.Empty(vm.Insights);
    }

    [Fact]
    public async Task QuickContext_ClearContextAndBackspaceEmptySource_RestoreTemporaryTargets()
    {
        await WithQuickContext(async (vm, _, _) =>
        {
            vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
            await TranslateQuick(vm, RussianAnswer);
            Assert.Equal("ja", vm.TargetSelected?.Iso);

            vm.ClearContextCommand.Execute(null);
            Assert.Equal("ru", vm.TargetSelected?.Iso);
        });

        var settings = QuickContextSettings();
        settings.TargetLang = "en";
        settings.QuickTranslateTargetLang = "en";
        var stub = new ContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ru");
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", vm.TargetSelected?.Iso);

        vm.SourceText = "";
        vm.ClearContextCommand.Execute(null);
        Assert.Equal("ru", vm.TargetSelected?.Iso);

        settings.LanguageRouteRules.Add(new LanguageRouteRule { SourceIso = "ja", TargetIso = "de" });
        vm.ClearSourceCommand.Execute(null);
        Assert.Equal("ru", vm.TargetSelected?.Iso);
        await TranslateQuick(vm, JapaneseChat);
        Assert.Equal("de", vm.TargetSelected?.Iso);
        vm.SourceText = "";
        Assert.Equal("ru", vm.TargetSelected?.Iso);
    }

    [Fact]
    public async Task QuickContext_ReplacedContextWithSharedTimestampPrefix_RedetectsLanguage()
    {
        await WithQuickContext(async (vm, stub, _) =>
        {
            vm.LoadContext("[14:20] Hello, are you coming to the meeting today?", IntPtr.Zero, preserveSession: false);
            Assert.Equal(LanguageNames.Label("en"), vm.ContextLanguageLabel);

            vm.ContextText = "[14:25] Bonjour, comment allez-vous aujourd'hui?";
            Assert.Equal(LanguageNames.Label("fr"), vm.ContextLanguageLabel);

            await TranslateQuick(vm, RussianAnswer);
            Assert.Equal("fr", stub.Sent[^1].To);
        });
    }

    [Fact]
    public async Task QuickContext_UseAsContext_PreservesPickedTargetWhenSourceWasLockedToIt()
    {
        var settings = QuickContextSettings();
        settings.TargetLang = "en";
        settings.QuickTranslateTargetLang = "en";
        var stub = new ContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "ru");
        await TranslateQuick(vm, RussianAnswer);
        Assert.Equal("ja", vm.TargetSelected?.Iso);

        vm.LockDetectedCommand.Execute(null);
        Assert.Equal("ru", vm.SourceSelected?.Iso);

        vm.UseAsContextCommand.Execute(null);
        Assert.Equal("auto", vm.SourceSelected?.Iso);
        Assert.Equal("ru", vm.TargetSelected?.Iso);
    }

    [Fact]
    public async Task QuickContext_ContextEditedDuringDetectAsync_UsesStartContextSnapshot()
    {
        var settings = QuickContextSettings();
        var detectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDetect = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingContextProvider
        {
            OnDetect = async (_, ct) =>
            {
                detectStarted.TrySetResult();
                return await allowDetect.Task.WaitAsync(ct);
            },
            OnTranslate = (_, _, _, _, _, _, _) => ("ok", false, new TokenUsage(10, 5, Estimated: false), null),
        };
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        vm.SourceText = "ok";
        var translateTask = vm.TranslateAsync();

        await detectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        vm.ContextText = "Können Sie mir bitte bis morgen die Rechnung schicken?";
        allowDetect.TrySetResult("ru");

        Assert.True(await translateTask, vm.Status);
        Assert.Single(provider.Calls);
        Assert.Equal(JapaneseChat, provider.Calls[0].Options.ReferenceText);
        Assert.Equal("ja", provider.Calls[0].To);
    }

    [Fact]
    public async Task QuickContext_LoadContextEmptyWithNoExistingContext_FocusesContextBox()
    {
        await WithQuickContext((vm, _, _) =>
        {
            var sourceFocus = 0;
            var contextFocus = 0;
            vm.SourceFocusRequested += (_, _) => sourceFocus++;
            vm.ContextFocusRequested += (_, _) => contextFocus++;

            vm.LoadContext("", IntPtr.Zero, preserveSession: false);
            Assert.Equal(1, contextFocus);
            Assert.Equal(0, sourceFocus);

            vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: true);
            contextFocus = 0;
            sourceFocus = 0;
            vm.LoadContext("", IntPtr.Zero, preserveSession: true);
            Assert.Equal(0, contextFocus);
            Assert.Equal(1, sourceFocus);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task QuickContext_UndoContextAfterAppendOutputToContext_PreservesLastEntry()
    {
        var settings = QuickContextSettings();
        var stub = new ContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        await TranslateQuick(vm, RussianAnswer);
        var entry = Assert.Single(history.Entries);
        Assert.True(vm.CanAppendOutputToContext);

        vm.AppendOutputToContextCommand.Execute(null);
        vm.UndoContextCommand.Execute(null);
        Assert.False(vm.IsOutputStale);

        vm.OutputText = "edited output";
        vm.CommitOutputEdit();
        Assert.Equal("edited output", entry.Output);
    }

    [Fact]
    public async Task QuickContext_CopyContextFromAndPrepareFallbackPopup_PreservesTranslationAndAutoPin()
    {
        var settings = QuickContextSettings();
        var stub = new ContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var sourceVm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
        using var fallbackVm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        sourceVm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        Assert.True(await sourceVm.TranslateContextAsync(), sourceVm.ContextTranslationError);
        sourceVm.ToggleContextTranslationCommand.Execute(null);
        Assert.False(sourceVm.IsContextTranslationExpanded);

        fallbackVm.CopyContextFrom(sourceVm);
        Assert.Equal(JapaneseChat, fallbackVm.ContextText);
        Assert.Equal("translated", fallbackVm.ContextTranslation);
        Assert.False(fallbackVm.IsContextTranslationExpanded);
        Assert.False(fallbackVm.ShowTranslateContextButton);
        Assert.True(fallbackVm.ShowToggleContextTranslationButton);

        fallbackVm.PrepareFallbackPopup();
        Assert.True(fallbackVm.IsPinned);
    }

    [Fact]
    public async Task QuickContext_ChangingOptionsWhileDraftingUntranslatedReply_DoesNotAutoSendToApi()
    {
        await WithQuickContext(async (vm, stub, _) =>
        {
            vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
            vm.SourceText = "Я думаю завтра пойти";

            vm.SelectedPreset = vm.PresetChoices[^1];
            vm.Tier = QualityTier.Best;
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "ru");
            vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "en");

            await AssertNoRequests(stub);

            Assert.True(await vm.TranslateAsync(), vm.Status);
            Assert.Single(stub.Sent);
            vm.SelectedPreset = vm.PresetChoices[0];
            await vm.WhenIdleAsync();
            Assert.Equal(2, stub.Sent.Count);
        });
    }

    [Fact]
    public async Task QuickContext_RuleBadgeHidesWhenTargetPreviewActive_PlaceholderAndCanTranslateAgainUpdate()
    {
        await WithQuickContext(async (vm, _, settings) =>
        {
            vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
            await TranslateQuick(vm, RussianAnswer);
            Assert.True(vm.HasRuleBadge);
            Assert.False(vm.HasTargetPreview);

            vm.SourceText = "Where should we meet tomorrow?";
            Assert.True(vm.HasTargetPreview);
            Assert.False(vm.HasRuleBadge);

            settings.LanguageRouteRules.Add(new LanguageRouteRule { SourceIso = "ru", TargetIso = "ja" });
            vm.ClearSourceCommand.Execute(null);
            Assert.Equal(Loc.T("Quick_SourceAnswerPlaceholder", LanguageNames.Label("ja")), vm.SourcePlaceholder);

            settings.LanguageRouteRules[0].TargetIso = "de";
            Assert.Equal(Loc.T("Quick_SourcePhrasePlaceholder"), vm.SourcePlaceholder);

            var notified = new List<string>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) notified.Add(e.PropertyName); };
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
            Assert.Contains(nameof(vm.CanTranslateContextAgain), notified);
        });
    }

    [Fact]
    public async Task QuickContext_ApplyFallbackFrom_RefreshesContextNoticeForRestoredRoute()
    {
        var settings = QuickContextSettings("https://p.example.com/v1");
        settings.SkipSecretCheckForLocalProviders = true;
        settings.Providers.Add(new ProviderConfig { Name = "Local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "llama" });
        settings.BasicProvider = "Local";
        settings.StandardProvider = "P";

        var stub = new ContextStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var pinnedVm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
        using var headlessVm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        pinnedVm.LoadContext("token=sk-1234567890abcdef1234567890abcdef hello", IntPtr.Zero, preserveSession: false);
        pinnedVm.Tier = QualityTier.Basic;
        Assert.Equal("", pinnedVm.ContextNotice);

        headlessVm.Tier = QualityTier.Standard;
        headlessVm.SourceText = "hello";
        pinnedVm.ApplyFallbackFrom(headlessVm, IntPtr.Zero);

        Assert.Equal(QualityTier.Standard, pinnedVm.Tier);
        Assert.Equal(Loc.T("VM_Quick_ContextSecretsMasked", 1), pinnedVm.ContextNotice);
    }

    [Fact]
    public async Task QuickContext_WhitespaceOnlySource_HidesAddToContextAndDisablesReplace()
    {
        await WithQuickContext(async (vm, _, _) =>
        {
            vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
            vm.SourceText = "   \t\r\n  ";

            Assert.False(vm.ShowAddToContextButton);
            Assert.False(vm.CanReplaceContext);
            Assert.Equal(Loc.T("Quick_OpenContextTip"), vm.AddToContextTip);

            var before = vm.ContextText;
            Assert.True(await vm.HandleShortcutForPlatformAsync(ShortcutKey.K, ctrl: true, shift: true, isMacOsOverride: false));
            Assert.Equal(before, vm.ContextText);
        });
    }

    [AvaloniaFact]
    public Task QuickContext_TallPopupWithNoticesAndSecretBanner_KeepsOutputAndFooterVisible() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);

            popup.Width = popup.MinWidth;
            popup.MaxHeight = 480;
            vm.LoadContext(string.Join("\n", Enumerable.Repeat("Speaker A: Please check every single detail of this long meeting agenda before tomorrow morning.", 10)), new IntPtr(7), preserveSession: false);
            vm.ContextTranslation = string.Join("\n", Enumerable.Repeat("Translation line covering the meeting agenda details and timing requirements for tomorrow.", 10));
            vm.ContextNotice = Loc.T("VM_Quick_ContextTooLong", QuickTranslateViewModel.MaxContextChars);
            vm.ContextTranslationError = Loc.T("VM_Quick_TooShort");
            vm.SourceText = "token=sk-1234567890abcdef1234567890abcdef\n" +
                            string.Join("\n", Enumerable.Repeat("Multi-line reply draft with additional scheduling notes and questions.", 10));
            vm.OutputText = "Line 1 of translation\nLine 2 of translation\nLine 3 of translation";
            Assert.True(vm.HasSecretWarning);

            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            var outputScroll = popup.FindControl<ScrollViewer>("OutputScroll")!;
            var footerRow = popup.FindControl<Grid>("FooterRow1Grid")!;
            var resizeGrip = popup.FindControl<Border>("ResizeGrip")!;
            var popupGrid = popup.FindControl<Grid>("PopupGrid")!;
            var rowHeights = string.Join(",", popupGrid.RowDefinitions.Select(r => $"{r.ActualHeight:F0}"));

            Assert.True(outputScroll.Bounds.Height >= 60, $"Expected OutputScroll >= 60 px, got {outputScroll.Bounds.Height:F1} px (popup {popup.Bounds.Height:F1}, rows=[{rowHeights}])");
            Assert.True(popup.Bounds.Height <= popup.MaxHeight + 1, $"Popup exceeded MaxHeight: bounds={popup.Bounds.Height:F1}, max={popup.MaxHeight:F1}, rows=[{rowHeights}]");
            var footerBottom = footerRow.TranslatePoint(new Point(0, footerRow.Bounds.Height), popup)!.Value.Y;
            Assert.True(footerBottom <= popup.Bounds.Height + 1, $"Footer clipped below popup: footerBottom={footerBottom:F1}, popupHeight={popup.Bounds.Height:F1}, rows=[{rowHeights}]");
            var gripBottom = resizeGrip.TranslatePoint(new Point(0, resizeGrip.Bounds.Height), popup)!.Value.Y;
            Assert.True(gripBottom <= popup.Bounds.Height + 1, $"ResizeGrip clipped below popup: gripBottom={gripBottom:F1}, popupHeight={popup.Bounds.Height:F1}, rows=[{rowHeights}]");

            // Also verify SizeToContent.Manual at compact height keeps OutputScroll >= 60 and Footer inside bounds.
            popup.MaxHeight = 450;
            popup.SizeToContent = SizeToContent.Manual;
            popup.Height = 450;
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            var rowHeights2 = string.Join(",", popupGrid.RowDefinitions.Select(r => $"{r.ActualHeight:F0}"));
            Assert.True(outputScroll.Bounds.Height >= 60, $"Manual mode OutputScroll collapsed to {outputScroll.Bounds.Height:F1} px (popup {popup.Bounds.Height:F1}, rows=[{rowHeights2}])");
            var footerBottom2 = footerRow.TranslatePoint(new Point(0, footerRow.Bounds.Height), popup)!.Value.Y;
            Assert.True(footerBottom2 <= popup.Bounds.Height + 1, $"Manual mode Footer clipped: footerBottom={footerBottom2:F1}, popupHeight={popup.Bounds.Height:F1}, rows=[{rowHeights2}]");
        }, QuickTranslateAction.ShowPopup);

    [AvaloniaFact]
    public Task QuickContext_ScheduleInitialFocus_DoesNotStealFocusFromContextBox() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            Dispatcher.UIThread.RunJobs();

            vm.LoadTrigger("Hello world", new IntPtr(7), preserveSession: true);
            var contextBox = popup.FindControl<TextBox>("ContextBox")!;
            contextBox.Focus();
            Assert.True(contextBox.IsKeyboardFocusWithin);

            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.SystemIdle);
            Assert.True(contextBox.IsKeyboardFocusWithin, $"ContextBox lost focus (popup.IsFocused={popup.IsFocused})");
            Assert.False(popup.IsFocused);
        }, QuickTranslateAction.ShowPopup);

    [AvaloniaFact]
    public Task QuickContext_ContextToolbarButtonWhileDrafting_AndEmptyContextFocus() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            var contextBox = popup.FindControl<TextBox>("ContextBox")!;
            var sourceBox = popup.FindControl<TextBox>("SourceBox")!;

            vm.LoadContext("", new IntPtr(7), preserveSession: false);
            Dispatcher.UIThread.RunJobs();
            Assert.True(contextBox.IsKeyboardFocusWithin);

            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: true);
            vm.SourceText = "Я думаю завтра";
            Dispatcher.UIThread.RunJobs();
            sourceBox.Focus();
            Assert.True(sourceBox.IsKeyboardFocusWithin);

            var collapseBtn = popup.FindControl<Button>("CollapseContextButton")!;
            var pt = collapseBtn.TranslatePoint(new Point(collapseBtn.Bounds.Width / 2, collapseBtn.Bounds.Height / 2), popup)!.Value;
            popup.MouseDown(pt, MouseButton.Left);
            popup.MouseUp(pt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsContextCollapsed);
            Assert.True(sourceBox.IsKeyboardFocusWithin);
        }, QuickTranslateAction.ShowPopup);

    [AvaloniaFact]
    public Task QuickContext_TakeSentReplySelection_SelectsAllOutsideTextPresenterAndSkipsScrollBar() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            await TranslateQuick(vm, "Да");
            vm.CopyCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            var sourceBox = popup.FindControl<TextBox>("SourceBox")!;
            Assert.True(sourceBox.Bounds.Height >= 30);

            sourceBox.SelectionStart = 0;
            sourceBox.SelectionEnd = 0;
            var scrollViewer = sourceBox.GetVisualDescendants().OfType<ScrollViewer>().First();
            var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, isPrimary: true);
            var props = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
            scrollViewer.RaiseEvent(new PointerReleasedEventArgs(
                scrollViewer, pointer, popup, new Point(10, 30), 0, props, KeyModifiers.None, MouseButton.Left));
            Assert.Equal("Да", sourceBox.SelectedText);

            vm.CopyCommand.Execute(null);
            sourceBox.SelectionStart = 0;
            sourceBox.SelectionEnd = 0;
            var scrollBar = sourceBox.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().First();
            scrollBar.RaiseEvent(new PointerReleasedEventArgs(
                scrollBar, pointer, popup, new Point(2, 2), 0, props, KeyModifiers.None, MouseButton.Left));
            Assert.Equal("", sourceBox.SelectedText);
        }, QuickTranslateAction.ShowPopup);

    [AvaloniaFact]
    public Task QuickContext_UpdateStatusLayout_PromotesUndoLinkWhenStatusIsEmpty() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            vm.ClearContextCommand.Execute(null);
            Assert.True(vm.ShowUndoContextInStatus);

            popup.Width = popup.MinWidth;
            vm.Status = "";
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            var footerRow = popup.FindControl<Grid>("FooterRow1Grid")!;
            var footerButtons = popup.FindControl<WrapPanel>("FooterButtonsPanel")!;
            var undoButton = popup.FindControl<Button>("UndoContextLinkButton")!;
            var statusArea = popup.FindControl<Grid>("StatusArea")!;

            footerButtons.MinWidth = Math.Max(0, footerRow.Bounds.Width - undoButton.Bounds.Width + 10);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, Grid.GetRow(statusArea));
        }, QuickTranslateAction.ShowPopup);

    [AvaloniaFact]
    public Task QuickContext_ContextLanguageChip_ContrastsAgainstContextRowBackground() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            var contextRow = popup.FindControl<Border>("ContextRow")!;
            var chip = popup.FindControl<ChipBadge>("ContextLanguageChip")!;

            var rowBrush = Assert.IsAssignableFrom<ISolidColorBrush>(contextRow.Background);
            var chipBrush = Assert.IsAssignableFrom<ISolidColorBrush>(chip.Background);
            Assert.NotEqual(rowBrush.Color, chipBrush.Color);
        }, QuickTranslateAction.ShowPopup);

    [Fact]
    public Task QuickContext_InvalidContextHotkey_IsOmittedFromContextPlaceholder() => WithQuickContext((vm, _, settings) =>
    {
        settings.GlobalHotkeyEnabled = true;
        settings.ContextHotkey = "NotAValidShortcut";
        Assert.Equal(Loc.T("Quick_ContextPlaceholder"), vm.ContextPlaceholder);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public async Task QuickContext_WaylandOpenPinnedPopup_UpdatesTargetAndEmptySelectionHintOnMainHotkey()
    {
        var savedCaps = LinuxSession.CurrentCapabilities;
        try
        {
            LinuxSession.RefreshFromEnvironment(
                isLinuxOverride: () => true,
                getEnv: k => k switch
                {
                    "XDG_SESSION_TYPE" => "wayland",
                    "WAYLAND_DISPLAY" => "wayland-0",
                    _ => null,
                });

            var settings = QuickContextSettings();
            settings.QuickTranslateAction = QuickTranslateAction.ShowPopup;
            var settingsService = new SettingsService(settings);
            var history = new History();
            var stub = new ContextStub();
            using var translation = new TranslationCoordinator(stub, settings, history);
            using var hotkeys = new GlobalHotkeyService(settingsService, isNativeWaylandOverride: () => true);
            var clipHost = new Window();
            clipHost.Show();
            var coordinator = new QuickTranslateCoordinator(
                settingsService,
                hotkeys,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translation, history) { AutoRetranslateDelayMs = 0 }),
                () => clipHost.Clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _, _, _, _, _) => { },
                openSettings: _ => { },
                isNativeWaylandOverride: () => true);

            try
            {
                await coordinator.HandleQuickTranslateAsync(new QuickTranslateTrigger(
                    JapaneseChat, IntPtr.Zero, default, FromDoubleCopy: false, AsContext: true,
                    ShellWindowId: 42, ShellAppName: "App A"));
                Dispatcher.UIThread.RunJobs();

                var popup = coordinator.QuickPopup!;
                var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
                Assert.True(vm.IsPinned);
                Assert.Equal("App A", vm.ShellTargetAppName);

                // Press main GlobalHotkey (AsContext = false) in App B (ShellWindowId = 99) with no selection.
                await coordinator.HandleQuickTranslateAsync(new QuickTranslateTrigger(
                    "", IntPtr.Zero, default, FromDoubleCopy: false, AsContext: false,
                    ShellWindowId: 99, ShellAppName: "App B"));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("App B", vm.ShellTargetAppName);
                Assert.Equal(Loc.T("Quick_WaylandSelectionUnavailable"), vm.Status);
            }
            finally
            {
                coordinator.CloseAll();
                clipHost.Close();
            }
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
            _ = savedCaps;
        }
    }

    [AvaloniaFact]
    public async Task QuickContext_WaylandActivePopupContextHotkeyWithoutExtension_DoesNotClobberStatusWithMissingSelectionHint()
    {
        try
        {
            LinuxSession.RefreshFromEnvironment(
                isLinuxOverride: () => true,
                getEnv: k => k switch
                {
                    "XDG_SESSION_TYPE" => "wayland",
                    "WAYLAND_DISPLAY" => "wayland-0",
                    _ => null,
                });

            var settings = QuickContextSettings();
            settings.QuickTranslateAction = QuickTranslateAction.ShowPopup;
            var settingsService = new SettingsService(settings);
            var history = new History();
            var stub = new ContextStub();
            using var translation = new TranslationCoordinator(stub, settings, history);
            using var hotkeys = new GlobalHotkeyService(settingsService, isNativeWaylandOverride: () => true);
            var clipHost = new Window();
            clipHost.Show();
            var coordinator = new QuickTranslateCoordinator(
                settingsService,
                hotkeys,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translation, history) { AutoRetranslateDelayMs = 0 }),
                () => clipHost.Clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _, _, _, _, _) => { },
                openSettings: _ => { },
                isNativeWaylandOverride: () => true);

            try
            {
                await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
                var popup = coordinator.QuickPopup!;
                var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
                vm.SourceText = "Hello from inside popup";
                popup.Activate();
                Dispatcher.UIThread.RunJobs();
                Assert.True(popup.IsActive);

                // Wayland without shell extension reports ShellWindowId = null; pressing ContextHotkey inside the active popup
                // must move SourceText to Context without overwriting Status with the external selection-unavailable hint.
                await coordinator.HandleQuickTranslateAsync(new QuickTranslateTrigger(
                    "", IntPtr.Zero, default, FromDoubleCopy: false, AsContext: true, ShellWindowId: null));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("Hello from inside popup", vm.ContextText);
                Assert.NotEqual(Loc.T("Quick_WaylandSelectionUnavailable"), vm.Status);
                Assert.False(vm.IsError);
            }
            finally
            {
                coordinator.CloseAll();
                clipHost.Close();
            }
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public Task QuickContext_ComboDropDownClosedWhileDraftingReply_ReturnsFocusToSourceBox() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            var sourceBox = popup.FindControl<TextBox>("SourceBox")!;
            var targetCombo = popup.FindControl<LanguagePicker>("TargetLangCombo")!;

            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            vm.SourceText = "Я думаю завтра пойти";
            popup.Activate();
            Dispatcher.UIThread.RunJobs();
            Assert.True(popup.IsActive);
            Assert.True(vm.IsTranslatePrimary);

            targetCombo.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            targetCombo.IsDropDownOpen = false;
            Dispatcher.UIThread.RunJobs();

            Assert.True(sourceBox.IsKeyboardFocusWithin, $"Expected SourceBox focus after closing dropdown while drafting (popup.IsFocused={popup.IsFocused})");
        }, QuickTranslateAction.ShowPopup);

    [Fact]
    public async Task QuickContext_EmptyContextTranslationOutput_DoesNotStampContextTranslationTarget()
    {
        var settings = QuickContextSettings();
        var provider = new RecordingContextProvider
        {
            OnTranslate = (_, _, _, _, _, _, _) => ("   ", false, new TokenUsage(10, 0, Estimated: false), null),
        };
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext("OK", IntPtr.Zero, preserveSession: false);
        Assert.False(await vm.TranslateContextAsync());
        Assert.True(vm.ShowTranslateContextButton);

        var targetField = typeof(QuickTranslateViewModel).GetField("contextTranslationTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(targetField.GetValue(vm));
    }

    [Fact]
    public void QuickContext_TailPreservingMasksAndIsReplacedContext_PropertyTests_TenThousandSeeds()
    {
        const int seeds = 10_000;
        var pieces = new[]
        {
            "hello", "world", " ", "\r\n", "\n", "\t", "設定画面", "日本語テスト",
            "مرحبا", "שלום", "😀", "🚀", "\u200B", "[REDACTED]", "token:",
        };
        var secretDelims = new[] { " ", "\n", "\r\n", "=", ":", "、" };
        var maskLen = SecretGuard.MaskText.Length;

        for (var seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed + 100_000);

            // 1. Build random text containing ASCII, CRLF, CJK, RTL, emoji surrogates, zero-width chars,
            // literal "[REDACTED]", and real API-key-like secrets.
            var sb = new System.Text.StringBuilder();
            var tokenCount = rng.Next(4, 24);
            var rawSecrets = new List<string>();
            for (var i = 0; i < tokenCount; i++)
            {
                if (rng.Next(6) == 0)
                {
                    var secret = $"sk-test{seed:D5}{i:D2}abcdef1234567890abcdef123456";
                    rawSecrets.Add(secret);
                    sb.Append(secretDelims[rng.Next(secretDelims.Length)]);
                    sb.Append(secret);
                    sb.Append(secretDelims[rng.Next(secretDelims.Length)]);
                }
                else
                {
                    sb.Append(pieces[rng.Next(pieces.Length)]);
                }
            }
            var raw = sb.ToString();
            var maxChars = rng.Next(1, Math.Max(2, raw.Length + 16));

            // Invariant A: TextChunker.TailStart matches TextChunker.Tail and never splits a UTF-16 surrogate pair.
            var tailStart = TextChunker.TailStart(raw, maxChars);
            var tail = TextChunker.Tail(raw, maxChars);
            Assert.Equal(tailStart == 0 ? raw : raw[tailStart..], tail);
            Assert.True(tail.Length <= maxChars, $"Seed {seed}: tail length {tail.Length} > maxChars {maxChars}");
            if (tail.Length > 0)
                Assert.False(char.IsLowSurrogate(tail[0]), $"Seed {seed}: tail starts with orphaned low surrogate");

            // Invariant B: SecretGuard.MaskWithLocations + TailPreservingMasks never leaks secrets,
            // never cuts inside an inserted [REDACTED], and counts only retained inserted masks.
            var (masked, maskStarts) = SecretGuard.MaskWithLocations(raw);
            foreach (var secret in rawSecrets)
                Assert.DoesNotContain(secret, masked, StringComparison.Ordinal);
            foreach (var start in maskStarts)
                Assert.Equal(SecretGuard.MaskText, masked.Substring(start, maskLen));

            var (alignedTail, retained) = QuickTranslateViewModel.TailPreservingMasks(masked, maskStarts, maxChars);
            Assert.True(alignedTail.Length <= maxChars, $"Seed {seed}: alignedTail length {alignedTail.Length} > {maxChars}");
            if (alignedTail.Length > 0)
                Assert.False(char.IsLowSurrogate(alignedTail[0]), $"Seed {seed}: alignedTail starts with orphaned low surrogate");

            var cutOffset = masked.Length - alignedTail.Length;
            var expectedRetained = 0;
            foreach (var start in maskStarts)
            {
                Assert.False(start < cutOffset && cutOffset < start + maskLen,
                    $"Seed {seed}: cutOffset {cutOffset} landed inside inserted mask [{start}..{start + maskLen})");
                if (start >= cutOffset)
                    expectedRetained++;
            }
            Assert.Equal(expectedRetained, retained);

            // Invariant C: IsReplacedContext symmetry, edit stability, and disjoint/shared-prefix replacement.
            var baseText = $"[{seed % 24:D2}:{(seed / 24) % 60:D2}] " + pieces[seed % pieces.Length] + " alpha beta gamma";
            var smallEdit = baseText + "!";
            var replaced = $"[{seed % 24:D2}:{(seed / 24) % 60:D2}] COMPLETELY DIFFERENT MESSAGE {seed}";
            Assert.Equal(
                QuickTranslateViewModel.IsReplacedContext(baseText, replaced),
                QuickTranslateViewModel.IsReplacedContext(replaced, baseText));
            Assert.False(QuickTranslateViewModel.IsReplacedContext(baseText, smallEdit), $"Seed {seed}: small edit marked replaced");
            Assert.True(QuickTranslateViewModel.IsReplacedContext(baseText, replaced), $"Seed {seed}: disjoint replacement with timestamp prefix missed");
        }
    }

    [AvaloniaFact]
    public Task QuickContext_KeepOutputVisible_IgnoresHiddenContextControls_WhenClosedOrCollapsed() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);

            popup.Width = popup.MinWidth;
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            var popupGrid = popup.FindControl<Grid>("PopupGrid")!;
            var popupBorder = popup.FindControl<Border>("PopupBorder")!;
            var sourceSectionBorder = popup.FindControl<Border>("SourceSectionBorder")!;
            var contextRow = popup.FindControl<Border>("ContextRow")!;
            var contextBox = popup.FindControl<TextBox>("ContextBox")!;
            var contextTrArea = popup.FindControl<Border>("ContextTranslationArea")!;
            var contextTrScroll = popup.FindControl<ScrollViewer>("ContextTranslationScroll")!;
            var sourceBox = popup.FindControl<TextBox>("SourceBox")!;

            double ComputeMaxHeightForRow2Content(double targetRow2Content)
            {
                var rows = popupGrid.RowDefinitions;
                var fixedAutoRows = rows[0].ActualHeight + rows[1].ActualHeight + rows[3].ActualHeight + rows[5].ActualHeight;
                var border = popupBorder.BorderThickness.Top + popupBorder.BorderThickness.Bottom;
                var row2Chrome = sourceSectionBorder.Padding.Top + sourceSectionBorder.Padding.Bottom +
                                 sourceSectionBorder.BorderThickness.Top + sourceSectionBorder.BorderThickness.Bottom;
                return Math.Ceiling(border + fixedAutoRows + 64 + row2Chrome + targetRow2Content);
            }

            // 1. Context closed: ContextBox.IsVisible is still locally true, but ContextRow is hidden.
            Assert.False(contextRow.IsVisible);
            Assert.True(contextBox.IsVisible);
            popup.MaxHeight = ComputeMaxHeightForRow2Content(150);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            Assert.Equal(126, sourceBox.MaxHeight);

            // 2. Context collapsed with an expanded context translation: ContextTranslationScroll.IsVisible stays locally true,
            //    while ContextTranslationArea is hidden.
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            vm.ContextTranslation = "Translated context";
            vm.IsContextTranslationExpanded = true;
            vm.IsContextCollapsed = true;
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            Assert.True(contextRow.IsVisible);
            Assert.False(contextBox.IsVisible);
            Assert.False(contextTrArea.IsVisible);
            Assert.True(contextTrScroll.IsVisible);

            popup.MaxHeight = ComputeMaxHeightForRow2Content(180);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            Assert.Equal(126, sourceBox.MaxHeight);

            // 3. Collapsed context without translation also uses compact collapsed chrome rather than expanded chrome (70).
            vm.ContextTranslation = "";
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            popup.MaxHeight = ComputeMaxHeightForRow2Content(180);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            Assert.Equal(126, sourceBox.MaxHeight);

            // 4. Collapsed context with a multi-line notice under tight MaxHeight still protects MinOutputHeight (64) and footer.
            vm.ContextNotice = new string('w', 240);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            popup.MaxHeight = ComputeMaxHeightForRow2Content(120);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            Assert.True(popupGrid.RowDefinitions[4].ActualHeight >= 64,
                $"Expected output row >= 64 under tight MaxHeight with collapsed ContextNotice, got {popupGrid.RowDefinitions[4].ActualHeight}");
        }, QuickTranslateAction.ShowPopup);

    [AvaloniaFact]
    public Task QuickContext_ClearAndUndoButtonClicks_ApplyFocusAfterCommandExecutes() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            var contextBox = popup.FindControl<TextBox>("ContextBox")!;
            var sourceBox = popup.FindControl<TextBox>("SourceBox")!;
            var clearBtn = popup.FindControl<Button>("ClearContextButton")!;
            var undoBtn = popup.FindControl<Button>("UndoContextLinkButton")!;

            void ClickControl(Control target)
            {
                Dispatcher.UIThread.RunJobs();
                popup.UpdateLayout();
                var pt = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), popup)!.Value;
                popup.MouseDown(pt, MouseButton.Left);
                popup.MouseUp(pt, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }

            // Scenario A: empty context open, clicking ClearContextButton hides ContextRow and moves focus to SourceBox.
            vm.LoadContext("", new IntPtr(7), preserveSession: false);
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();
            Assert.True(vm.IsContextVisible);
            Assert.False(vm.HasContext);
            Assert.True(contextBox.IsFocused);

            ClickControl(clearBtn);
            Assert.False(vm.IsContextVisible);
            Assert.True(sourceBox.IsFocused, $"Expected SourceBox focus after clearing empty context (popup.IsFocused={popup.IsFocused})");

            // Scenario B: context with untranslated draft cleared, then restored via footer UndoContextLinkButton.
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            vm.SourceText = "Привет";
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            ClickControl(clearBtn);
            Assert.False(vm.IsContextVisible);
            Assert.True(vm.ShowUndoContextInStatus);
            Assert.False(vm.IsTranslatePrimary);
            Assert.True(undoBtn.IsVisible);

            ClickControl(undoBtn);
            Assert.True(vm.IsContextVisible);
            Assert.True(vm.HasContext);
            Assert.True(vm.IsTranslatePrimary);
            Assert.True(sourceBox.IsFocused, $"Expected SourceBox focus after undoing cleared context with draft (popup.IsFocused={popup.IsFocused})");
        }, QuickTranslateAction.ShowPopup);

    [AvaloniaFact]
    public Task QuickContext_ContextMenuClosed_RespectsDropdownsDeactivation_AndMenuItemClicks() =>
        WithPasteResultCoordinator(async (coordinator, _) =>
        {
            await coordinator.HandleTrayQuickTranslateAsync(fromClipboard: false);
            var popup = coordinator.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            var sourceBox = popup.FindControl<TextBox>("SourceBox")!;
            var sourceLangCombo = popup.FindControl<LanguagePicker>("SourceLangCombo")!;
            var menuButton = popup.FindControl<Button>("ContextMenuButton")!;
            var menu = Assert.IsType<MenuFlyout>(menuButton.Flyout);
            MenuItem Item(string name) => menu.Items.OfType<MenuItem>().Single(item => item.Name == name);

            popup.Activate();
            Dispatcher.UIThread.RunJobs();
            Assert.True(popup.IsActive);

            // 1. Clicking ReplaceContextItem via real MenuItem ClickEvent -> Command + Flyout close focuses SourceBox.
            vm.LoadContext(JapaneseChat, new IntPtr(7), preserveSession: false);
            vm.SourceText = "Привет";
            Dispatcher.UIThread.RunJobs();
            popup.UpdateLayout();

            menu.ShowAt(menuButton);
            Dispatcher.UIThread.RunJobs();
            var replaceItem = Item("ReplaceContextItem");
            Assert.True(replaceItem.IsEffectivelyEnabled);
            var menuClickMethod = typeof(MenuItem).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            menuClickMethod.Invoke(replaceItem, [new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)]);
            menu.Hide();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Привет", vm.ContextText);
            Assert.Equal("", vm.SourceText);
            Assert.True(sourceBox.IsFocused, $"Expected SourceBox focus after ReplaceContextItem click (popup.IsFocused={popup.IsFocused})");

            // 1b. Clicking UndoContextItem restores previous context and returns focus to SourceBox.
            menu.ShowAt(menuButton);
            Dispatcher.UIThread.RunJobs();
            var undoItem = Item("UndoContextItem");
            Assert.True(undoItem.IsEffectivelyEnabled);
            menuClickMethod.Invoke(undoItem, [new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)]);
            menu.Hide();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(JapaneseChat, vm.ContextText);
            Assert.Equal("Привет", vm.SourceText);
            Assert.True(vm.IsTranslatePrimary);
            Assert.True(sourceBox.IsFocused, $"Expected SourceBox focus after UndoContextItem click (popup.IsFocused={popup.IsFocused})");

            // 2. If another dropdown opens while MenuFlyout closes, PostInitialFocus must not steal focus to SourceBox.
            menu.ShowAt(menuButton);
            Dispatcher.UIThread.RunJobs();
            menuButton.Focus();
            sourceLangCombo.IsDropDownOpen = true;
            menu.Hide();
            Dispatcher.UIThread.RunJobs();

            Assert.True(sourceLangCombo.IsDropDownOpen);
            Assert.False(sourceBox.IsFocused, "PostInitialFocus should not steal focus while another dropdown is open");
            sourceLangCombo.IsDropDownOpen = false;
            Dispatcher.UIThread.RunJobs();

            // 3. If the window deactivates (user clicked another app) and the menu closes, OnContextMenuClosed must not re-focus SourceBox.
            menu.ShowAt(menuButton);
            Dispatcher.UIThread.RunJobs();
            menuButton.Focus();
            typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popup, null);
            Assert.False(popup.IsActive);
            menu.Hide();
            Dispatcher.UIThread.RunJobs();

            Assert.False(sourceBox.IsFocused, "OnContextMenuClosed should not re-focus SourceBox after window deactivation");
        }, QuickTranslateAction.ShowPopup);

    [Fact]
    public async Task QuickContext_ClearContextAfterFailedOrCancelledReply_ClearsRuleBadgeText()
    {
        // 1. Cancelled reply translation (default target restored via RestoreRuleBaseTarget).
        var settings = QuickContextSettings();
        settings.TargetLang = "ru";
        settings.QuickTranslateTargetLang = "ru";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new BlockingCancelProvider(started);
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };

        vm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        vm.SourceText = RussianAnswer;
        var run = vm.TranslateAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("ja", vm.TargetSelected?.Iso);
        Assert.NotEmpty(vm.RuleBadgeText);
        Assert.True(vm.HasRuleBadge);

        vm.CancelCommand.Execute(null);
        Assert.False(await run);
        Assert.False(vm.IsBusy);

        vm.ClearContextCommand.Execute(null);
        Assert.Equal("ru", vm.TargetSelected?.Iso);
        Assert.Equal("", vm.RuleBadgeText);
        Assert.False(vm.HasRuleBadge);

        // 2. Failed reply translation (manually picked target restored via RestorePickedTarget).
        var manualSettings = QuickContextSettings();
        manualSettings.TargetLang = "en";
        manualSettings.QuickTranslateTargetLang = "en";
        var failingProvider = new FailingQuickProvider();
        using var failCoordinator = new TranslationCoordinator(failingProvider, manualSettings, history);
        using var failVm = new QuickTranslateViewModel(new SettingsService(manualSettings), failCoordinator, history) { AutoRetranslateDelayMs = 0 };

        failVm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        failVm.TargetSelected = failVm.TargetLanguages.First(l => l.Iso == "ru"); // changes from "en" -> sets userPickedTargetManually = true
        failVm.SourceText = RussianAnswer;
        Assert.False(await failVm.TranslateAsync());

        Assert.True(failVm.IsError);
        Assert.Equal("ja", failVm.TargetSelected?.Iso);
        Assert.NotEmpty(failVm.RuleBadgeText);
        Assert.True(failVm.HasRuleBadge);

        failVm.ClearContextCommand.Execute(null);
        Assert.Equal("ru", failVm.TargetSelected?.Iso);
        Assert.Equal("", failVm.RuleBadgeText);
        Assert.False(failVm.HasRuleBadge);

        // 3. When SourceSelected was locked to the base target language, ClearContext keeps TargetSelected on "ja"
        //    so RuleBadgeText stays aligned with the unchanged target.
        using var lockedVm = new QuickTranslateViewModel(new SettingsService(settings), failCoordinator, history) { AutoRetranslateDelayMs = 0 };
        lockedVm.LoadContext(JapaneseChat, IntPtr.Zero, preserveSession: false);
        lockedVm.SourceText = RussianAnswer;
        Assert.False(await lockedVm.TranslateAsync());
        Assert.Equal("ja", lockedVm.TargetSelected?.Iso);
        Assert.NotEmpty(lockedVm.RuleBadgeText);
        Assert.True(lockedVm.CanLockDetected);

        lockedVm.LockDetectedCommand.Execute(null);
        Assert.Equal("ru", lockedVm.SourceSelected?.Iso);
        lockedVm.ClearContextCommand.Execute(null);
        Assert.Equal("ja", lockedVm.TargetSelected?.Iso);
        Assert.NotEmpty(lockedVm.RuleBadgeText);
        Assert.True(lockedVm.HasRuleBadge);
    }

    sealed class BlockingCancelProvider(TaskCompletionSource started) : ITranslationProvider
    {
        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("ru");
        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", new List<Alternative>()));
        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(new List<WordInsight>());
        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(existing);
        public Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("");
        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(source);
    }

    sealed class FailingQuickProvider : ITranslationProvider
    {
        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            throw new System.Net.Http.HttpRequestException("simulated failure");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("ru");
        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", new List<Alternative>()));
        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(new List<WordInsight>());
        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(existing);
        public Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("");
        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(source);
    }

    [Fact]
    public Task QuickContext_EditingUnsureContextToUndetectableText_ClearsStaleLanguage() => WithQuickContext((vm, _, _) =>
    {
        vm.LoadContext("123456 設定画面", IntPtr.Zero, preserveSession: false);
        Assert.True(vm.HasContextLanguage);
        Assert.Equal(LanguageNames.Label("zh"), vm.ContextLanguageLabel);

        // Editing down to digits/punctuation is not a full replacement, and no language can be detected.
        vm.ContextText = "123456";
        Assert.False(vm.HasContextLanguage);
        Assert.Equal("", vm.ContextLanguageLabel);

        // Adding Kana afterward still upgrades to confident Japanese.
        vm.ContextText = "123456 設定画面です";
        Assert.True(vm.HasContextLanguage);
        Assert.Equal(LanguageNames.Label("ja"), vm.ContextLanguageLabel);
        return Task.CompletedTask;
    });
}
