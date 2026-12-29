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
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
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
}
