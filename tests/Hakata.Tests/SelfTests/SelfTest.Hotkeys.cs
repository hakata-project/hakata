using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hakata;

public partial class SelfTest
{
    sealed class EchoTranslationStub : StubTranslationProvider
    {
        public int DetectCalls;
        public int TranslateCalls;
        public string? LastFrom;
        public string? LastTo;
        public QualityTier? LastTier;
        public TranslationOptions? LastOptions;
        public string DetectResult = "en";

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            Interlocked.Increment(ref DetectCalls);
            return Task.FromResult(DetectResult);
        }

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            LastFrom = from;
            LastTo = to;
            LastTier = tier;
            LastOptions = options;
            Interlocked.Increment(ref TranslateCalls);
            await Task.Yield();
            yield return $"[{from}->{to}] ";
            yield return text;
        }
    }

    sealed class PartialThenCancelStub : StubTranslationProvider
    {
        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            yield return "partial";
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Theory]
    [InlineData("Ctrl+Alt+T", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x54u, "Ctrl+Alt+T")]
    [InlineData("alt + control + q", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x51u, "Ctrl+Alt+Q")]
    [InlineData("Ctrl+Shift+Space", HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x20u, "Ctrl+Shift+Space")]
    [InlineData("Win+F9", HotkeyModifiers.Win, 0x78u, "Win+F9")]
    [InlineData("Ctrl+Period", HotkeyModifiers.Control, 0xBEu, "Ctrl+.")]
    public void GlobalHotkeyParserAcceptsValidCombos(string input, HotkeyModifiers expectedMods, uint expectedVk, string expectedCanonical)
    {
        var ok = GlobalHotkeyParser.TryParse(input, out var binding, out var error);

        Assert.True(ok, error);
        Assert.NotNull(binding);
        Assert.Equal(expectedMods, binding.Modifiers);
        Assert.Equal(expectedVk, binding.VirtualKey);
        Assert.Equal(expectedCanonical, binding.Canonical);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("T")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+UnknownKey")]
    public void GlobalHotkeyParserRejectsInvalidCombos(string input)
    {
        var ok = GlobalHotkeyParser.TryParse(input, out var binding, out var error);

        Assert.False(ok);
        Assert.Null(binding);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void DoubleCopyDetectorTriggersOnlyOnMatchingCopyWithinWindow()
    {
        var detector = new DoubleCopyDetector();
        var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        // First copy
        Assert.False(detector.OnClipboardText("hello", t0));
        // Duplicate OS notification within < 80ms must not trigger
        Assert.False(detector.OnClipboardText("hello", t0 + TimeSpan.FromMilliseconds(30)));
        // Transient EmptyClipboard null between copies must not wipe the first copy
        Assert.False(detector.OnClipboardText(null, t0 + TimeSpan.FromMilliseconds(150)));
        // Second real copy at 600ms (within 800ms window) triggers
        Assert.True(detector.OnClipboardText("hello", t0 + TimeSpan.FromMilliseconds(600)));
        // State reset after trigger: a third copy does not immediately trigger
        Assert.False(detector.OnClipboardText("hello", t0 + TimeSpan.FromMilliseconds(750)));

        // Different text does not trigger
        Assert.False(detector.OnClipboardText("world", t0 + TimeSpan.FromMilliseconds(1000)));

        // Too late (> 800ms) does not trigger
        Assert.False(detector.OnClipboardText("world", t0 + TimeSpan.FromMilliseconds(2000)));

        // SuppressFor blocks internal clipboard writes
        var tSuppress = t0 + TimeSpan.FromSeconds(5);
        detector.SuppressFor(TimeSpan.FromMilliseconds(400), tSuppress);
        Assert.False(detector.OnClipboardText("abc", tSuppress + TimeSpan.FromMilliseconds(100)));
        Assert.False(detector.OnClipboardText("abc", tSuppress + TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public void DoubleCopyDetectorNeedsANewKeyPressWhenThePlatformReportsThem()
    {
        var detector = new DoubleCopyDetector();
        var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.False(detector.OnClipboardText("hello", t0, copyKeyPressedAt: t0));
        // The app writes the text again after the same press
        Assert.False(detector.OnClipboardText("hello", t0.AddMilliseconds(300), copyKeyPressedAt: t0));
        Assert.True(detector.OnClipboardText("hello", t0.AddMilliseconds(500), copyKeyPressedAt: t0.AddMilliseconds(490)));
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    public async Task HeldCopyKeyIsNotADoubleCopy(int keyRepeatMs)
    {
        using var service = new GlobalHotkeyService(new SettingsService(new AppSettings()));
        var detector = new DoubleCopyDetector(minInterval: TimeSpan.FromMilliseconds(40));
        var delay = GlobalHotkeyService.MacOsHeldCopyConfirmDelay;
        var held = new List<Task<bool>>();
        var seenCopies = 0;
        var lastDoubleCopyAt = 0L;
        var stalled = false;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 2000) // the macOS clipboard polling while Cmd+C is down
        {
            var copies = clock.ElapsedMilliseconds < 500 ? 1 : 2 + (int)((clock.ElapsedMilliseconds - 500) / keyRepeatMs);
            if (copies != seenCopies && detector.OnClipboardText("same", DateTimeOffset.UtcNow))
            {
                var now = Stopwatch.GetTimestamp();
                stalled |= lastDoubleCopyAt != 0 && Stopwatch.GetElapsedTime(lastDoubleCopyAt, now) >= delay;
                lastDoubleCopyAt = now;
                held.Add(service.IsSingleDoubleCopyAsync(delay, TestContext.Current.CancellationToken));
            }
            seenCopies = copies;
            await Task.Delay(65, TestContext.Current.CancellationToken);
        }
        var single = await Task.WhenAll(held);
        // a runner that stalls this long leaves a real pause between the copies: that is no longer a held key
        Assert.SkipWhen(stalled, "the test machine stalled while simulating the held key");
        Assert.True(held.Count > 2);
        // The key goes up at the end, so nothing follows the last double copy; the ones before it still rule it out.
        Assert.All(single, Assert.False);

        await Task.Delay(600, TestContext.Current.CancellationToken);
        Assert.True(await service.IsSingleDoubleCopyAsync(delay, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DoubleCtrlCTrackerCapturesPreCopySequenceAndHonorsWindow()
    {
        var tracker = new DoubleCtrlCTracker();
        var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.False(tracker.OnPress(10, t0, out _));
        // Within < 40ms (bounce) ignored
        Assert.False(tracker.OnPress(11, t0 + TimeSpan.FromMilliseconds(20), out _));
        // Second Ctrl+C within window triggers and reports sequence before the first press
        Assert.True(tracker.OnPress(11, t0 + TimeSpan.FromMilliseconds(350), out var seqBeforeFirst));
        Assert.Equal(10u, seqBeforeFirst);

        // Resets after trigger
        Assert.False(tracker.OnPress(12, t0 + TimeSpan.FromMilliseconds(500), out _));
        // Expired (> 800ms) does not trigger
        Assert.False(tracker.OnPress(12, t0 + TimeSpan.FromMilliseconds(1500), out _));
    }

    [Fact]
    public void DoubleCtrlCTrackerNeedsTheSameShortcutTwice()
    {
        const ushort c = 0x43;
        var tracker = new DoubleCtrlCTracker();
        var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        bool Press(bool shift, int ms)
        {
            tracker.SetShortcut(c, shift);
            return tracker.OnPress(1, t0.AddMilliseconds(ms), out _);
        }

        // Ctrl+Shift+C copies in a terminal, Ctrl+C stops the program
        Assert.False(Press(shift: true, 0));
        Assert.False(Press(shift: false, 300));
        // The last press still counts as the first one
        Assert.True(Press(shift: false, 600));

        Assert.False(Press(shift: true, 2000));
        Assert.True(Press(shift: true, 2300));
    }

    [Fact]
    public async Task QuickTranslateViewModelTranslatesSwapsAndEmitsActions()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator) { MacOsAccessibilityOverride = () => true };

        Assert.False(vm.CanOpenInMain);

        var hwnd = new IntPtr(0x1234);
        vm.SourceText = "hello";
        Assert.True(vm.CanOpenInMain);
        vm.TargetWindow = hwnd;
        var ok = await vm.TranslateAsync();

        Assert.True(ok);
        Assert.Equal("[en->ru] hello", vm.OutputText);
        Assert.True(vm.HasOutput);
        Assert.True(vm.CanInsert);
        Assert.Equal(ShortcutPlatform.FormatShortcut("Paste translation into the active app (Enter / Ctrl+Shift+Enter)"), vm.PasteTip);
        Assert.False(vm.IsError);

        string? copied = null;
        IntPtr insertedHwnd = IntPtr.Zero;
        string? insertedText = null;
        string? openedSrc = null;
        HistoryEntry? openedEntry = null;
        var closeCount = 0;

        vm.CopyRequested += text => copied = text;
        vm.InsertRequested += (h, text) => { insertedHwnd = h; insertedText = text; };
        vm.OpenInMainRequested += (src, _, _, entry) => { openedSrc = src; openedEntry = entry; };
        vm.CloseRequested += (_, _) => closeCount++;

        vm.CopyCommand.Execute(null);
        Assert.Equal("[en->ru] hello", copied);

        vm.InsertCommand.Execute(null);
        Assert.Equal(hwnd, insertedHwnd);
        Assert.Equal("[en->ru] hello", insertedText);

        vm.OpenInMainCommand.Execute(null);
        Assert.Equal("hello", openedSrc);
        Assert.NotNull(openedEntry);
        Assert.Equal(3, closeCount);

        var ct = TestContext.Current.CancellationToken;
        vm.SourceSelected = vm.SourceLanguages.Find(l => l.Iso == "en");
        await Task.Delay(50, ct);
        var callsBeforeSwap = stub.TranslateCalls;
        vm.SwapCommand.Execute(null);
        await Task.Delay(50, ct);
        Assert.Equal("ru", vm.SourceSelected?.Iso);
        Assert.Equal("en", vm.TargetSelected?.Iso);
        Assert.Equal(callsBeforeSwap + 1, stub.TranslateCalls);
    }

    [Fact]
    public async Task QuickTranslateDefaultsToAutoDetectAndFlipsTargetWhenSourceMatchesTarget()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var stub = new EchoTranslationStub { DetectResult = "ru" };
        using var coordinator = new TranslationCoordinator(stub, settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator);

        // Even though settings.SourceLang is "en", Quick Translate must start in "auto".
        Assert.Equal("auto", vm.SourceSelected?.Iso);

        // Unambiguous Russian text ("ы") skips DetectAsync and flips target ru -> en before translating once.
        vm.SourceText = "Привет, мы дома";
        var ok = await vm.TranslateAsync();

        Assert.True(ok);
        Assert.Equal(0, stub.DetectCalls);
        Assert.Equal(1, stub.TranslateCalls);
        Assert.Equal("ru", stub.LastFrom);
        Assert.Equal("en", stub.LastTo);
        Assert.Equal("en", vm.TargetSelected?.Iso);
        Assert.Equal("[ru->en] Привет, мы дома", vm.OutputText);

        // Local detector recognizes "Hello world" as English with 0 DetectAsync tokens and flips target ru -> en? -> wait:
        // when settings.SourceLang is "ru" and settings.TargetLang is "en", "Hello world" detects "en" (0 DetectAsync tokens)
        // and flips target to "ru".
        var settingsEn = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "ru",
            TargetLang = "en",
        };
        var stub2 = new EchoTranslationStub { DetectResult = "en" };
        using var coord2 = new TranslationCoordinator(stub2, settingsEn, new History());
        using var vm2 = new QuickTranslateViewModel(new SettingsService(settingsEn), coord2);
        vm2.SourceText = "Hello world";
        Assert.True(await vm2.TranslateAsync());
        Assert.Equal(0, stub2.DetectCalls);
        Assert.Equal(1, stub2.TranslateCalls);
        Assert.Equal("en", stub2.LastFrom);
        Assert.Equal("ru", stub2.LastTo);
        Assert.Equal("ru", vm2.TargetSelected?.Iso);

        // Truly ambiguous short token falls back to DetectAsync and still flips target before translating.
        vm2.SourceText = "";
        vm2.TargetSelected = vm2.TargetLanguages.Find(l => l.Iso == "en");
        vm2.SourceText = "ok";
        Assert.True(await vm2.TranslateAsync());
        Assert.Equal(1, stub2.DetectCalls);
        Assert.Equal(2, stub2.TranslateCalls);
        Assert.Equal("en", stub2.LastFrom);
        Assert.Equal("ru", stub2.LastTo);
    }

    [Fact]
    public async Task QuickTranslateLoadTriggerResetsToAutoAndSkipsSameLanguageWithoutPair()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "auto",
            TargetLang = "en",
        };
        var stub = new EchoTranslationStub { DetectResult = "en" };
        using var coordinator = new TranslationCoordinator(stub, settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator);

        // Even if source was previously set to English, a new trigger resets to Auto-detect.
        vm.SourceSelected = vm.SourceLanguages.Find(l => l.Iso == "en");
        vm.LoadTrigger("こんにちは", IntPtr.Zero);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal("auto", vm.SourceSelected?.Iso);
        Assert.Equal("ja", stub.LastFrom);
        Assert.Equal("en", stub.LastTo);
        Assert.Equal(0, stub.DetectCalls);

        // When detected is "en", target is "en", and no paired language exists, do not waste translation tokens.
        var callsBefore = stub.TranslateCalls;
        vm.SourceText = "Hello there";
        var okSame = await vm.TranslateAsync();
        Assert.False(okSame);
        Assert.Equal(callsBefore, stub.TranslateCalls);
        Assert.Contains("English", vm.Status);
    }

    [Fact]
    public async Task QuickTranslateUsesIndependentDefaultsPresetsTierAndPin()
    {
        var customPreset = new TranslationPreset
        {
            Id = "legal-1",
            Name = "Legal",
            Formality = Formality.Formal,
            Complexity = Complexity.Complex,
            Context = "Use strict legal terms.",
        };
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            // Main window state that Quick Translate must NOT blindly copy once pinned/configured:
            SourceLang = "fr",
            TargetLang = "de",
            Tier = QualityTier.Best,
            Options = new TranslationOptions
            {
                Formality = Formality.Informal,
                Context = "Main window casual context",
                Presets = [customPreset],
            },
            QuickTranslateTargetLang = "ru",
            QuickTranslateFallbackLang = "en",
            QuickTranslatePresetId = QuickTranslatePresets.FormalId,
            QuickTranslateTier = QualityTier.Basic,
        };
        var stub = new EchoTranslationStub();
        var settingsService = new SettingsService(settings);
        using var coordinator = new TranslationCoordinator(stub, settings, new History());
        using var vm = new QuickTranslateViewModel(settingsService, coordinator);

        Assert.Equal("ru", vm.TargetSelected?.Iso);
        Assert.True(vm.IsTargetPinned);
        Assert.Equal(QuickTranslatePresets.FormalId, vm.SelectedPreset.Id);
        Assert.Equal(QualityTier.Basic, vm.Tier);

        // Translates using Quick Translate's own Formal preset + Basic tier, not MainWindow's Informal/Best.
        vm.LoadTrigger("Hello world", IntPtr.Zero);
        await Task.Delay(60, TestContext.Current.CancellationToken);
        Assert.Equal("en", stub.LastFrom);
        Assert.Equal("ru", stub.LastTo);
        Assert.Equal(QualityTier.Basic, stub.LastTier);
        Assert.Equal(Formality.Formal, stub.LastOptions?.Formality);
        Assert.Equal("", stub.LastOptions?.Context);

        // Switching to a saved user preset in the popup applies it immediately without mutating MainWindow options.
        var legalChoice = vm.PresetChoices.First(p => p.Id == "legal-1");
        vm.SelectedPreset = legalChoice;
        vm.SelectBestTierCommand.Execute(null);
        await Task.Delay(60, TestContext.Current.CancellationToken);
        Assert.Equal("Use strict legal terms.", stub.LastOptions?.Context);
        Assert.Equal(QualityTier.Best, stub.LastTier);
        Assert.Equal("Main window casual context", settings.Options.Context);

        // Pin/unpin toggles QuickTranslateTargetLang cleanly.
        vm.TogglePinTargetCommand.Execute(null);
        Assert.Equal("", settings.QuickTranslateTargetLang);
        Assert.False(vm.IsTargetPinned);

        vm.TargetSelected = vm.TargetLanguages.Find(l => l.Iso == "ja");
        vm.TogglePinTargetCommand.Execute(null);
        Assert.Equal("ja", settings.QuickTranslateTargetLang);
        Assert.True(vm.IsTargetPinned);
    }

    [Fact]
    public async Task QuickTranslateViewModelReturnsFalseWhenCancelledAfterPartialStream()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        using var coordinator = new TranslationCoordinator(new PartialThenCancelStub(), settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator);
        vm.SourceText = "hello";

        var task = vm.TranslateAsync();
        await Task.Delay(30, TestContext.Current.CancellationToken);
        coordinator.Cancel();
        var ok = await task;

        Assert.False(ok);
        Assert.Equal("Cancelled", vm.Status);
    }

    [Fact]
    public void SettingsValidatorAndViewModelValidateAndNormalizeGlobalHotkey()
    {
        var providers = new List<ProviderConfig>
        {
            new() { Name = "p1", BaseUrl = "https://example.com/v1", Model = "m1" },
        };

        var invalid = SettingsValidator.Validate(
            providers, [], "", "", "", [],
            globalHotkeyEnabled: true, globalHotkey: "T");
        Assert.NotNull(invalid);

        var disabledInvalid = SettingsValidator.Validate(
            providers, [], "", "", "", [],
            globalHotkeyEnabled: false, globalHotkey: "T");
        Assert.Null(disabledInvalid);

        var settings = new AppSettings { Providers = providers };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        Assert.False(vm.IsDirty);

        vm.GlobalHotkey = "alt + ctrl + k";
        vm.DoubleCopyEnabled = false;
        vm.QuickTranslateProtectSecrets = false;
        Assert.True(vm.IsDirty);

        vm.ContextHotkey = "alt+ctrl+j";
        vm.SaveCommand.Execute(null);
        Assert.False(vm.IsDirty);
        Assert.Equal("Ctrl+Alt+K", settings.GlobalHotkey);
        Assert.Equal("Ctrl+Alt+J", settings.ContextHotkey);
        Assert.False(settings.DoubleCopyEnabled);
        Assert.False(settings.QuickTranslateProtectSecrets);
    }

    [AvaloniaFact]
    public async Task QuickTranslateWindowAllowsLanguageSelectionWithoutTitleBarDragHijack()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator);
        var window = new QuickTranslateWindow(vm);
        try
        {
            window.Show();
            Assert.False(QuickTranslateWindow.ShouldStartWindowDrag(window.SourceLangCombo));
            Assert.False(QuickTranslateWindow.ShouldStartWindowDrag(window.TargetLangCombo));
            Assert.True(QuickTranslateWindow.ShouldStartWindowDrag(window.TitleBar));
            Assert.Equal("Paste to app", window.PasteButton.Content);
            Assert.Equal("Open in Hakata", window.PasteInHakataButton.Content);

            vm.LoadTrigger("hello", IntPtr.Zero);
            await Task.Delay(50, TestContext.Current.CancellationToken);

            var german = vm.TargetLanguages.Find(l => l.Iso == "de");
            Assert.NotNull(german);
            window.TargetLangCombo.SelectedItem = german;
            await Task.Delay(50, TestContext.Current.CancellationToken);

            Assert.Equal("de", vm.TargetSelected?.Iso);
            Assert.Equal("[en->de] hello", vm.OutputText);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateWindowEnterPastesToTargetAppWhenOpenedWithText()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator) { MacOsAccessibilityOverride = () => true };
        var window = new QuickTranslateWindow(vm);
        var targetHwnd = new IntPtr(0x1234);
        IntPtr insertedHwnd = IntPtr.Zero;
        string? insertedText = null;
        var closed = false;
        vm.InsertRequested += (h, text) => { insertedHwnd = h; insertedText = text; };
        window.Closed += (_, _) => closed = true;
        try
        {
            // MainWindow.ShowQuickPopup populates the trigger before showing so Opened sees SourceText.
            vm.LoadTrigger("hello", targetHwnd);
            window.Show();
            window.Activate();
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Pump(5);

            Assert.True(vm.CanInsert);
            Assert.False(window.SourceBox.IsKeyboardFocusWithin);
            Assert.True(window.IsFocused);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(5);

            Assert.Equal(targetHwnd, insertedHwnd);
            Assert.Equal("[en->ru] hello", insertedText);
            Assert.Equal("hello", vm.SourceText);
            Assert.True(closed);
        }
        finally
        {
            if (!closed) window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateWindowEnterPastesEvenWhenLoadTriggerRunsAfterShow()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator) { MacOsAccessibilityOverride = () => true };
        var window = new QuickTranslateWindow(vm);
        var targetHwnd = new IntPtr(0x5678);
        IntPtr insertedHwnd = IntPtr.Zero;
        string? insertedText = null;
        var closed = false;
        vm.InsertRequested += (h, text) => { insertedHwnd = h; insertedText = text; };
        window.Closed += (_, _) => closed = true;
        try
        {
            window.Show();
            window.Activate();
            vm.LoadTrigger("hello", targetHwnd);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Pump(5);

            Assert.True(vm.CanInsert);
            Assert.False(window.SourceBox.IsKeyboardFocusWithin);
            Assert.True(window.IsFocused);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(5);

            Assert.Equal(targetHwnd, insertedHwnd);
            Assert.Equal("[en->ru] hello", insertedText);
            Assert.Equal("hello", vm.SourceText);
            Assert.True(closed);
        }
        finally
        {
            if (!closed) window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateWindowKeepsSourceBoxFocusWhenOpenedEmpty()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator) { MacOsAccessibilityOverride = () => true };
        var window = new QuickTranslateWindow(vm);
        var targetHwnd = new IntPtr(0x9ABC);
        var inserted = false;
        vm.InsertRequested += (_, _) => inserted = true;
        try
        {
            vm.LoadTrigger("", targetHwnd);
            window.Show();
            window.Activate();
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Pump(5);

            Assert.True(window.SourceBox.IsKeyboardFocusWithin);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(5);

            Assert.False(inserted);
            Assert.Contains("\n", vm.SourceText);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task ScriptMismatchAutoDetectsInBothQuickAndMainTranslate()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "ja",
            TargetLang = "en",
        };
        var stub = new EchoTranslationStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);

        // 1. Quick Translate: user manually picked Japanese, then translates Russian text -> auto-detects "ru" with 0 detect calls.
        using var quickVm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history);
        quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "ja");
        quickVm.SourceText = "Привет, мы дома";
        Assert.True(await quickVm.TranslateAsync());

        Assert.Equal("auto", quickVm.SourceSelected?.Iso);
        Assert.Equal("ru", stub.LastFrom);
        Assert.Equal("en", stub.LastTo);
        Assert.Equal(0, stub.DetectCalls);
        Assert.Equal("[ru->en] Привет, мы дома", quickVm.OutputText);

        // 2. Main Window: user had Japanese selected as source and translates Russian text -> switches to Detect Language and translates.
        using var mainVm = new TranslateViewModel(
            new SettingsService(settings),
            history,
            coordinator,
            new StubSpeech(),
            new StubCatalog(),
            new FakeRecorder(),
            new FakePlayer());
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "ja");
        mainVm.SourceText = "Japanese";
        mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "en");
        mainVm.TargetText = "English";
        mainVm.InputText = "Привет, мы дома";

        await mainVm.TranslateAsync();

        Assert.Equal("auto", mainVm.SourceSelected?.Iso);
        Assert.Equal("auto", settings.SourceLang);
        Assert.Equal("ru", stub.LastFrom);
        Assert.Equal("en", stub.LastTo);
        Assert.Equal(0, stub.DetectCalls);
        Assert.Equal("Detected (Russian)", mainVm.Detected);
        Assert.Equal("", mainVm.LanguageHint);
        Assert.False(mainVm.LanguageHintIsWarn);
        Assert.True(mainVm.SwapCommand.CanExecute(null));
        Assert.True(mainVm.LockDetectedCommand.CanExecute(null));
        Assert.Equal("[ru->en] Привет, мы дома", mainVm.OutputText);

        // Clicking the Detected chip locks Russian as the explicit source language and hides the chip.
        mainVm.LockDetectedCommand.Execute(null);
        Assert.Equal("ru", mainVm.SourceSelected?.Iso);
        Assert.Equal("ru", settings.SourceLang);
        Assert.Equal("", mainVm.Detected);
        Assert.False(mainVm.LockDetectedCommand.CanExecute(null));

        // Reset back to auto-detect via mismatch and verify Swap moves detected Russian into Target.
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "ja");
        mainVm.SourceText = "Japanese";
        await mainVm.TranslateAsync();
        Assert.True(mainVm.SwapCommand.CanExecute(null));
        mainVm.SwapCommand.Execute(null);
        Assert.Equal("en", mainVm.SourceSelected?.Iso);
        Assert.Equal("ru", mainVm.TargetSelected?.Iso);
        Assert.Equal("", mainVm.Detected);

        // Detect Language cannot be swapped into Target, and Website URL is no longer offered.
        Assert.DoesNotContain(mainVm.SourceLanguages, l => l.Iso == "url");
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "auto");
        Assert.False(mainVm.SwapCommand.CanExecute(null));

        // 3. Exact reverse-pair paste: Russian -> Japanese selected, user accidentally pastes Japanese -> flips to ja -> ru (never ja -> ja).
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "ru");
        mainVm.SourceText = "Russian";
        mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "ja");
        mainVm.TargetText = "Japanese";
        mainVm.InputText = "こんにちは";

        await mainVm.TranslateAsync();

        Assert.Equal("auto", mainVm.SourceSelected?.Iso);
        Assert.Equal("ru", mainVm.TargetSelected?.Iso);
        Assert.Equal("ja", stub.LastFrom);
        Assert.Equal("ru", stub.LastTo);
        Assert.Contains("flipped target to Russian", mainVm.LanguageHint);
        Assert.False(mainVm.LanguageHintIsWarn);
        Assert.Equal("[ja->ru] こんにちは", mainVm.OutputText);

        // Unknown typed language keeps warn styling on LanguageHint.
        mainVm.SourceSelected = null;
        mainVm.SourceText = "notalanguage";
        await mainVm.TranslateAsync();
        Assert.True(mainVm.LanguageHintIsWarn);

        // Same in Quick Translate: Russian -> Japanese selected, Japanese text pasted -> flips to ja -> ru, and Swap uses detected language.
        quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "ru");
        quickVm.TargetSelected = quickVm.TargetLanguages.Find(l => l.Iso == "ja");
        quickVm.SourceText = "こんにちは";
        Assert.True(await quickVm.TranslateAsync());

        Assert.Equal("auto", quickVm.SourceSelected?.Iso);
        Assert.Equal("ru", quickVm.TargetSelected?.Iso);
        Assert.Equal("ja", stub.LastFrom);
        Assert.Equal("ru", stub.LastTo);
        Assert.Equal("[ja->ru] こんにちは", quickVm.OutputText);
        Assert.True(quickVm.LockDetectedCommand.CanExecute(null));
        quickVm.LockDetectedCommand.Execute(null);
        Assert.Equal("ja", quickVm.SourceSelected?.Iso);
        Assert.Equal("", quickVm.Detected);
        Assert.True(quickVm.CanSwap);
        quickVm.SwapCommand.Execute(null);
        Assert.Equal("ru", quickVm.SourceSelected?.Iso);
        Assert.Equal("ja", quickVm.TargetSelected?.Iso);
    }

    [Fact]
    public async Task QuickTranslateUpdatesMainHistoryAndSpendLabelImmediately()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
                SourceLang = "en",
                TargetLang = "ru",
                InputPricePerMTok = 10.0,
                OutputPricePerMTok = 20.0,
            };
            using var history = new History(dir);
            var stub = new PaidTranslationStub(0.0125);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            var settingsService = new SettingsService(settings);

            var mainVm = new TranslateViewModel(
                settingsService,
                history,
                coordinator,
                new StubSpeech(),
                new StubCatalog(),
                new FakeRecorder(),
                new FakePlayer());

            Assert.Empty(mainVm.History.Entries);
            Assert.False(mainVm.History.HasSpend);

            using var quickVm = new QuickTranslateViewModel(settingsService, coordinator, history);
            quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "en");
            quickVm.SourceText = "hello";
            Assert.True(await quickVm.TranslateAsync());

            Assert.Single(mainVm.History.Entries);
            Assert.True(mainVm.History.HasSpend);
            Assert.Equal("~$0.0125 spent", mainVm.History.SpendLabel);

            // Disposing TranslateViewModel unsubscribes HistoryViewModel from History.Changed cleanly.
            mainVm.Dispose();
            quickVm.SourceText = "world";
            Assert.True(await quickVm.TranslateAsync());
            Assert.Single(mainVm.History.Entries);
            Assert.Equal("~$0.0125 spent", mainVm.History.SpendLabel);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task SameLanguageSelectionAutoSwapsAndAutoDetectNeverTranslatesToItself()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var mainVm = new TranslateViewModel(
            new SettingsService(settings),
            history,
            coordinator,
            new StubSpeech(),
            new StubCatalog(),
            new FakeRecorder(),
            new FakePlayer());

        // 1. MainWindow: picking Target's language as Source auto-swaps Target to previous Source.
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "en");
        mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "ru");
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "ru");
        Assert.Equal("ru", mainVm.SourceSelected?.Iso);
        Assert.Equal("en", mainVm.TargetSelected?.Iso);

        // Picking Source's language as Target auto-swaps Source back to previous Target.
        mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "ru");
        Assert.Equal("en", mainVm.SourceSelected?.Iso);
        Assert.Equal("ru", mainVm.TargetSelected?.Iso);

        // 2. MainWindow: starting from auto -> ru does NOT silently jump Target; picking ru -> ru also stays put and refuses to translate same-to-same.
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "auto");
        mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "ru");
        var callsBefore = stub.TranslateCalls;
        mainVm.InputText = "Привет, мы дома";
        await mainVm.TranslateAsync();
        Assert.Equal(callsBefore, stub.TranslateCalls);
        Assert.Equal("ru", mainVm.TargetSelected?.Iso);
        Assert.Equal("Detected (Russian)", mainVm.Detected);
        Assert.Contains("Russian", mainVm.LanguageHint);
        Assert.False(mainVm.LanguageHintIsWarn);

        // Picking Target's language from Detect Language does not hijack Target from history; Translate refuses same-to-same calmly.
        mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "ru");
        Assert.Equal("ru", mainVm.SourceSelected?.Iso);
        Assert.Equal("ru", mainVm.TargetSelected?.Iso);
        await mainVm.TranslateAsync();
        Assert.Equal(callsBefore, stub.TranslateCalls);
        Assert.Contains("Russian", mainVm.LanguageHint);
        Assert.False(mainVm.LanguageHintIsWarn);

        // 3. QuickTranslate: 1-to-1 swap for explicit pair; from auto it does NOT hijack Target on manual pick and blocks explicit same-to-same.
        using var quickVm = new QuickTranslateViewModel(new SettingsService(settings), coordinator);
        quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "en");
        quickVm.TargetSelected = quickVm.TargetLanguages.Find(l => l.Iso == "ru");
        quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "ru");
        Assert.Equal("ru", quickVm.SourceSelected?.Iso);
        Assert.Equal("en", quickVm.TargetSelected?.Iso);
        quickVm.TargetSelected = quickVm.TargetLanguages.Find(l => l.Iso == "ru");
        Assert.Equal("en", quickVm.SourceSelected?.Iso);
        Assert.Equal("ru", quickVm.TargetSelected?.Iso);

        quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "auto");
        quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "ru");
        Assert.Equal("ru", quickVm.SourceSelected?.Iso);
        Assert.Equal("ru", quickVm.TargetSelected?.Iso);
        quickVm.SourceText = "Привет";
        var quickCallsBefore = stub.TranslateCalls;
        Assert.False(await quickVm.TranslateAsync());
        Assert.Equal(quickCallsBefore, stub.TranslateCalls);
        Assert.Contains("Russian", quickVm.Status);
    }

    [AvaloniaFact]
    public void FavoriteLanguagesToggleAndSyncBetweenMainAndQuickTranslate()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            SourceLang = "auto",
            TargetLang = "en",
            FavoriteLanguages = ["ja"],
        };
        var settingsSvc = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var mainVm = new TranslateViewModel(
            settingsSvc,
            history,
            coordinator,
            new StubSpeech(),
            new StubCatalog(),
            new FakeRecorder(),
            new FakePlayer());
        using var quickVm = new QuickTranslateViewModel(settingsSvc, coordinator, history);

        // Initial catalog puts Detect Language, then Japanese (favorite).
        Assert.Equal("ja", mainVm.SourceLanguages[1].Iso);
        Assert.True(mainVm.SourceLanguages[1].IsFavorite);
        Assert.Equal("ja", mainVm.TargetLanguages[0].Iso);
        Assert.Equal("ja", quickVm.TargetLanguages[0].Iso);

        // Source is "auto": cannot favorite Detect Language.
        Assert.False(mainVm.CanFavoriteSource);
        Assert.False(mainVm.ToggleSourceFavoriteCommand.CanExecute(null));

        // Concrete target ("en"): star it from main window and verify both VMs update live.
        Assert.True(mainVm.CanFavoriteTarget);
        Assert.False(mainVm.IsTargetFavorite);
        mainVm.ToggleTargetFavoriteCommand.Execute(null);
        Assert.Equal(["ja", "en"], settings.FavoriteLanguages);
        Assert.True(mainVm.IsTargetFavorite);
        Assert.True(quickVm.IsTargetFavorite);
        Assert.Equal("en", mainVm.TargetLanguages[1].Iso);
        Assert.True(mainVm.TargetLanguages[1].IsFavorite);
        Assert.Equal("en", quickVm.TargetLanguages[1].Iso);
        Assert.True(quickVm.TargetLanguages[1].IsFavorite);

        // Switching quick target to German and starring it from QuickTranslateWindow syncs back to mainVm.
        var window = new QuickTranslateWindow(quickVm);
        try
        {
            window.Show();
            quickVm.TargetSelected = quickVm.TargetLanguages.Find(l => l.Iso == "de");
            Assert.False(quickVm.IsTargetFavorite);
            Assert.True(quickVm.ToggleTargetFavoriteCommand.CanExecute(null));
            quickVm.ToggleTargetFavoriteCommand.Execute(null);
            Assert.Equal(["ja", "en", "de"], settings.FavoriteLanguages);
            Assert.True(quickVm.IsTargetFavorite);
            Assert.Equal("de", mainVm.TargetLanguages[2].Iso);
            Assert.True(mainVm.TargetLanguages[2].IsFavorite);

            // Unstar German from QuickTranslateWindow.
            quickVm.ToggleTargetFavoriteCommand.Execute(null);
            Assert.Equal(["ja", "en"], settings.FavoriteLanguages);
            Assert.False(quickVm.IsTargetFavorite);
            Assert.False(mainVm.TargetLanguages.First(l => l.Iso == "de").IsFavorite);
        }
        finally
        {
            window.Close();
        }

        // Smart target fallback uses FavoriteLanguages when history is empty and detected == target ("en").
        var smart = LocalLanguageDetector.ResolveSmartTarget("en", "en", settings, history: []);
        Assert.Equal("ja", smart);
    }

    [AvaloniaFact]
    public void LanguagePickerPopoverSearchesStarsAndCancelsSafely()
    {
        var items = new List<LangItem>
        {
            new("auto", "Detect Language"),
            new("ja", "Japanese", IsFavorite: true),
            new("en", "English"),
            new("de", "German"),
            new("es", "Spanish"),
        };
        string? toggledIso = null;
        var picker = new Hakata.Controls.LanguagePicker
        {
            Width = 220,
            ItemsSource = items,
            SelectedItem = items[2],
            ToggleFavoriteCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<string>(iso => toggledIso = iso),
        };
        var window = new Window { Width = 400, Height = 300, Content = picker };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // Clicking the trigger button opens the full list without filtering down to "English".
            var triggerBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Button>()
                .FirstOrDefault();
            Assert.NotNull(triggerBtn);
            triggerBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.True(picker.IsDropDownOpen);
            var popup = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault();
            Assert.NotNull(popup?.Child);
            var searchBox = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<TextBox>()
                .FirstOrDefault(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Search language");
            var list = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<ListBox>().FirstOrDefault();
            Assert.NotNull(searchBox);
            Assert.NotNull(list);

            static List<string> RowNames(ListBox lb) =>
                lb.ItemsSource?.Cast<object?>()
                    .Select(x => x?.GetType().GetProperty("Item")?.GetValue(x)?.ToString() ?? "")
                    .ToList() ?? [];

            Assert.Equal(["Detect Language", "Japanese", "English", "German", "Spanish"], RowNames(list));

            // Typing inside the popup search filters by name or ISO code, putting exact ISO matches first.
            searchBox.Text = "es";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(["Spanish", "Japanese", "English"], RowNames(list));

            // Clear search resets the query while leaving the selected language ("English") untouched.
            var clearSearchBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<Button>()
                .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Clear search");
            Assert.NotNull(clearSearchBtn);
            clearSearchBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("", searchBox.Text);
            Assert.Equal("en", picker.SelectedItem?.Iso);
            Assert.Equal(["Detect Language", "Japanese", "English", "German", "Spanish"], RowNames(list));

            // Starring a row invokes ToggleFavoriteCommand without closing the popup or changing SelectedItem.
            var starBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(list)
                .OfType<Button>()
                .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Add German to favorite languages");
            Assert.NotNull(starBtn);
            starBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("de", toggledIso);
            Assert.True(picker.IsDropDownOpen);
            Assert.Equal("en", picker.SelectedItem?.Iso);

            // Escape closes the popup and keeps "English" selected.
            searchBox.Text = "ger";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            searchBox.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                Source = searchBox,
            });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsDropDownOpen);
            Assert.Equal("en", picker.SelectedItem?.Iso);

            // Reopen, search "ger", and press Enter to select German.
            triggerBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            searchBox.Text = "ger";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            searchBox.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                Source = searchBox,
            });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsDropDownOpen);
            Assert.Equal("de", picker.SelectedItem?.Iso);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void GlobalHotkeyBuildsEmptyPopupTriggerWithoutClipboard()
    {
        var cursor = new Avalonia.PixelPoint(120, 240);
        var externalHwnd = new IntPtr(0x1234);

        var externalTrigger = GlobalHotkeyService.BuildGlobalHotkeyTrigger(externalHwnd, ownWindow: false, cursor);
        Assert.Equal("", externalTrigger.Text);
        Assert.Equal(externalHwnd, externalTrigger.TargetWindow);
        Assert.Equal(cursor, externalTrigger.CursorPosition);
        Assert.False(externalTrigger.FromDoubleCopy);

        var ownTrigger = GlobalHotkeyService.BuildGlobalHotkeyTrigger(externalHwnd, ownWindow: true, cursor);
        Assert.Equal("", ownTrigger.Text);
        Assert.Equal(IntPtr.Zero, ownTrigger.TargetWindow);
        Assert.Equal(cursor, ownTrigger.CursorPosition);
        Assert.False(ownTrigger.FromDoubleCopy);
    }

    [Fact]
    public async Task QuickTranslateViewModelCancelsInFlightRunOnEmptyOrSameLanguageAndResetsBusy()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        using var coordinator = new TranslationCoordinator(new PartialThenCancelStub(), settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator);

        // 1. In-flight run cleared to empty + TranslateAsync must cancel the active run and reset IsBusy.
        vm.SourceSelected = vm.SourceLanguages.Find(l => l.Iso == "en");
        vm.SourceText = "hello";
        var inFlight = vm.TranslateAsync();
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.True(vm.IsBusy);

        vm.SourceText = "   ";
        var emptyOk = await vm.TranslateAsync();
        Assert.False(emptyOk);
        Assert.False(vm.IsBusy);
        Assert.Equal("Nothing to translate.", vm.Status);
        Assert.False(await inFlight);

        // 2. In-flight run interrupted by explicit same-language TranslateAsync must cancel the prior run cleanly.
        vm.SourceText = "hello";
        var secondRun = vm.TranslateAsync();
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.True(vm.IsBusy);

        vm.SourceSelected = vm.SourceLanguages.Find(l => l.Iso == "auto");
        vm.SourceSelected = vm.SourceLanguages.Find(l => l.Iso == "ru");
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.False(vm.IsBusy);
        Assert.Contains("Russian", vm.Status);
        Assert.False(await secondRun);
    }

    [Fact]
    public async Task QuickTranslateViewModelCloseWindowCommandClosesImmediatelyWhileBusy()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        using var coordinator = new TranslationCoordinator(new PartialThenCancelStub(), settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator);
        var closeCount = 0;
        vm.CloseRequested += (_, _) => closeCount++;

        vm.SourceText = "hello";
        var task = vm.TranslateAsync();
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.True(vm.IsBusy);

        // CancelCommand stops translation first without closing; CloseWindowCommand closes immediately.
        vm.CancelCommand.Execute(null);
        Assert.False(await task);
        Assert.Equal(0, closeCount);

        vm.SourceText = "world";
        var task2 = vm.TranslateAsync();
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.True(vm.IsBusy);

        vm.CloseWindowCommand.Execute(null);
        Assert.Equal(1, closeCount);
        vm.Dispose();
        Assert.False(await task2);
    }

    [AvaloniaFact]
    public async Task QuickTranslateWindowOpenedEmptyKeepsSourceBoxFocusWhenUserTypes()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, new History());
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator);
        var window = new QuickTranslateWindow(vm);
        try
        {
            vm.LoadTrigger("", new IntPtr(0x1234));
            window.Show();
            window.Activate();
            Assert.True(window.SourceBox.IsKeyboardFocusWithin);

            // Simulate the user typing immediately after opening empty; background focus pass must not steal focus.
            vm.SourceText = "hello";
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Pump(10);

            Assert.True(window.SourceBox.IsKeyboardFocusWithin);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void SettingsServiceNormalizeSanitizesQuickTranslateFieldsAndSettingsViewModelSyncsPresets()
    {
        var raw = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            """
            {
              "Providers": [{ "Name": "p1", "BaseUrl": "https://example.com/v1", "Model": "m1" }],
              "GlobalHotkey": null,
              "QuickTranslateTargetLang": "url",
              "QuickTranslateFallbackLang": "auto",
              "QuickTranslatePresetId": "deleted-preset-id",
              "Options": {
                "Presets": [{ "Id": "p-keep", "Name": "Keep" }]
              }
            }
            """,
            AppJson.Options)!;
        raw.QuickTranslateAction = (QuickTranslateAction)99;
        raw.QuickTranslateTier = (QualityTier)99;

        SettingsService.Normalize(raw);
        Assert.Equal(AppSettings.DefaultGlobalHotkey, raw.GlobalHotkey);
        Assert.Equal("", raw.QuickTranslateTargetLang);
        Assert.Equal("", raw.QuickTranslateFallbackLang);
        Assert.Equal("", raw.QuickTranslatePresetId);
        Assert.Equal(QuickTranslateAction.ShowPopup, raw.QuickTranslateAction);
        Assert.Equal(QualityTier.Standard, raw.QuickTranslateTier);

        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(raw), http);
        Assert.DoesNotContain(vm.QuickPresetChoices, p => p.Name == "Code");

        vm.Presets.NewPresetName = "Code";
        vm.Presets.AddPresetCommand.Execute(null);
        Assert.Contains(vm.QuickPresetChoices, p => p.Name == "Code");
        Assert.False(vm.IsDirty);

        vm.Presets.NewPresetName = "Code Review";
        vm.Presets.RenamePresetCommand.Execute(null);
        Assert.Contains(vm.QuickPresetChoices, p => p.Name == "Code Review");
        Assert.DoesNotContain(vm.QuickPresetChoices, p => p.Name == "Code");
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyServiceClipboardActionsAndDisposeAreSafe()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
        };
        var settingsService = new SettingsService(settings);
        using var hotkeyService = new GlobalHotkeyService(settingsService);
        var window = new Window { Width = 200, Height = 100 };
        window.Show();
        try
        {
            var clipboard = window.Clipboard;
            Assert.NotNull(clipboard);

            Assert.True(await hotkeyService.TryCopyTextAsync("copied-text", clipboard));
            Assert.Equal("copied-text", await ReadCopiedAsync());
            Assert.True(await hotkeyService.PasteToWindowAsync(IntPtr.Zero, "pasted-text", clipboard));
            Assert.Equal("pasted-text", await ReadCopiedAsync());
            Assert.False(await hotkeyService.TryCopyTextAsync("", clipboard));

            // on macOS the app writes to the system clipboard, not to the one of the test window
            async Task<string?> ReadCopiedAsync() =>
                MacOsInput.TryGetPasteboardString() ?? await GlobalHotkeyService.TryReadClipboardTextAsync(clipboard);

            hotkeyService.Dispose();
            hotkeyService.Dispose();
            hotkeyService.ApplySettings();
            hotkeyService.Detach();
        }
        finally
        {
            window.Close();
        }
    }

    sealed class PaidTranslationStub(double reportedCost) : StubTranslationProvider
    {
        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return $"[{from}->{to}] {text}";
            onUsage?.Invoke(new TokenUsage(100, 50, Estimated: false, ReportedCost: reportedCost));
        }
    }

    sealed class StubSpeech : ISpeechProvider
    {
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) => Task.FromResult("");
        public Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct) =>
            Task.FromResult((Array.Empty<byte>(), "audio/mpeg", 0.0));
    }

    sealed class StubCatalog : IModelCatalog
    {
        public Task<List<ModelListing>> ListModelCatalogAsync(ProviderRoute route, CancellationToken ct = default) =>
            Task.FromResult(new List<ModelListing>());
    }

    [Fact]
    public async Task QuickTranslatePausesOnSecretsUntilExplicitlyAllowedOrCleared()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator, history);

        var apiKey = string.Concat("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        vm.LoadTrigger(apiKey, IntPtr.Zero);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.True(vm.HasSecretWarning);
        Assert.True(vm.IsSecretBlocked);
        Assert.Equal(0, stub.DetectCalls);
        Assert.Equal(0, stub.TranslateCalls);
        Assert.Empty(history.Entries);
        Assert.Equal("", vm.OutputText);

        // Changing target language or tier or hitting Translate must not bypass the block.
        vm.TargetSelected = vm.TargetLanguages.Find(l => l.Iso == "de");
        vm.Tier = QualityTier.Best;
        Assert.False(await vm.TranslateAsync());
        Assert.Equal(0, stub.TranslateCalls);
        Assert.Empty(history.Entries);

        // Explicit override allows translating that exact text.
        await vm.TranslateAnywayCommand.ExecuteAsync(null);
        Assert.True(vm.HasSecretWarning);
        Assert.False(vm.IsSecretBlocked);
        Assert.Equal(1, stub.TranslateCalls);
        Assert.Equal($"[en->de] {apiKey}", vm.OutputText);

        // Changing SourceText to another secret immediately re-arms the block.
        vm.SourceText = string.Concat("eyJ", "hbGciOiJIUzI1NiJ9.", "eyJ", "zdWIiOiIxMjM0NTY3ODkwIn0.", "SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c");
        Assert.True(vm.HasSecretWarning);
        Assert.True(vm.IsSecretBlocked);
        Assert.Equal("", vm.OutputText);
        Assert.False(await vm.TranslateAsync());
        Assert.Equal(1, stub.TranslateCalls);

        // Clearing wipes text and warning state.
        vm.ClearSourceCommand.Execute(null);
        Assert.Equal("", vm.SourceText);
        Assert.False(vm.HasSecretWarning);
        Assert.False(vm.IsSecretBlocked);

        // Disabling the setting permits translation without pausing.
        settings.QuickTranslateProtectSecrets = false;
        vm.LoadTrigger(apiKey, IntPtr.Zero);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(vm.HasSecretWarning);
        Assert.False(vm.IsSecretBlocked);
        Assert.Equal(2, stub.TranslateCalls);
    }

    [AvaloniaFact]
    public async Task QuickTranslatePasteResultFallsBackToWarningPopupOnSecret()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateAction = QuickTranslateAction.PasteResult,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var mainVm = new TranslateViewModel(
            settingsService,
            history,
            coordinator,
            new StubSpeech(),
            new StubCatalog(),
            new FakeRecorder(),
            new FakePlayer());
        using var hotkeyService = new GlobalHotkeyService(settingsService);
        var mainWindow = new MainWindow(
            settingsService,
            mainVm,
            () => throw new InvalidOperationException("Settings not expected"),
            hotkeyService,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, coordinator, history)));

        try
        {
            await mainWindow.HandleQuickTranslateAsync(new QuickTranslateTrigger(
                string.Concat("ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
                new IntPtr(0x1234),
                default,
                FromDoubleCopy: true));

            Assert.Equal(0, stub.DetectCalls);
            Assert.Equal(0, stub.TranslateCalls);
            Assert.Empty(history.Entries);
            Assert.NotNull(mainWindow.QuickPopup);
            var popupVm = Assert.IsType<QuickTranslateViewModel>(mainWindow.QuickPopup!.DataContext);
            Assert.True(popupVm.HasSecretWarning);
            Assert.True(popupVm.IsSecretBlocked);
            Assert.True(mainWindow.QuickPopup.SecretWarningBanner.IsVisible);
            Assert.Contains("secret", popupVm.Status, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            mainWindow.QuickPopup?.Close();
            mainWindow.ForceClose();
        }
    }

    [Fact]
    public async Task QuickTranslateMaskAndTranslateRedactsSecretsAndTranslates()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator, history);

        vm.LoadTrigger("Translate this config: db_password: SuperSecret123", IntPtr.Zero);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.True(vm.HasSecretWarning);
        Assert.True(vm.IsSecretBlocked);
        Assert.True(vm.CanMaskSecret);
        Assert.Equal(0, stub.TranslateCalls);

        await vm.MaskAndTranslateCommand.ExecuteAsync(null);

        Assert.Equal("Translate this config: db_password: [REDACTED]", vm.SourceText);
        Assert.False(vm.HasSecretWarning);
        Assert.False(vm.IsSecretBlocked);
        Assert.False(vm.CanMaskSecret);
        Assert.Equal(1, stub.TranslateCalls);
        Assert.Equal("[en->ru] Translate this config: db_password: [REDACTED]", vm.OutputText);
    }

    [Fact]
    public async Task QuickTranslateDispose_DoesNotCancelIdleCoordinatorAndTierButtonsRepublish()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "de",
            QuickTranslateTier = QualityTier.Standard,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new GatedTranslationStub(started, release);
        using var coordinator = new TranslationCoordinator(provider, settings, history);

        var mainTask = coordinator.TranslateAsync("Hello", "en", "de", QualityTier.Standard, _ => { });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var quickVm = new QuickTranslateViewModel(settingsService, coordinator, history);
        var changed = new List<string?>();
        quickVm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        quickVm.SelectStandardTierCommand.Execute(null);
        Assert.Contains(nameof(QuickTranslateViewModel.IsStandardTier), changed);

        // Disposing an idle QuickTranslateViewModel must not cancel the main translation on the shared coordinator.
        quickVm.Dispose();
        release.SetResult();
        var outcome = await mainTask;
        Assert.Equal("Hallo", outcome.Entry.Output);
    }

    [Fact]
    public async Task QuickTranslatePinStaleDebounceCollapseAndErrorSettingsLinkWork()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator, history)
        {
            AutoRetranslateDelayMs = 40,
        };

        var closed = 0;
        var copied = "";
        vm.CloseRequested += (_, _) => closed++;
        vm.CopyRequested += text => copied = text;

        // Long text starts collapsed and expands cleanly.
        var longSource = new string('a', 90);
        vm.LoadTrigger(longSource, IntPtr.Zero);
        Assert.True(vm.CanCollapseSource);
        Assert.True(vm.IsSourceCollapsed);
        vm.ExpandSource();
        Assert.False(vm.IsSourceCollapsed);

        // Wait for initial trigger translation to finish.
        for (var i = 0; i < 40 && (vm.IsBusy || string.IsNullOrEmpty(vm.OutputText)); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.False(vm.IsOutputStale);

        // Editing source marks output stale immediately and debounced auto-retranslate refreshes it.
        vm.SourceText = "Hello updated";
        Assert.True(vm.IsOutputStale);
        for (var i = 0; i < 40 && (vm.IsOutputStale || vm.IsBusy || !vm.OutputText.Contains("Hello updated")); i++)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.False(vm.IsOutputStale);
        Assert.Contains("Hello updated", vm.OutputText);

        // When pinned, Copy keeps the window open and reports Copied.
        vm.TogglePinWindowCommand.Execute(null);
        Assert.True(vm.IsPinned);
        vm.CopyCommand.Execute(null);
        Assert.Equal(vm.OutputText, copied);
        Assert.Equal(0, closed);
        Assert.Equal(Loc.T("VM_Quick_Copied"), vm.Status);

        // When unpinned, Copy closes the window.
        vm.TogglePinWindowCommand.Execute(null);
        Assert.False(vm.IsPinned);
        vm.CopyCommand.Execute(null);
        Assert.Equal(1, closed);

        // Missing provider sets error + Settings tab link.
        var noProviderSettings = new AppSettings();
        using var noProviderCoord = new TranslationCoordinator(stub, noProviderSettings, history);
        using var noProviderVm = new QuickTranslateViewModel(new SettingsService(noProviderSettings), noProviderCoord, history);
        int? openedTab = null;
        noProviderVm.OpenSettingsRequested += tab => openedTab = tab;
        noProviderVm.SourceText = "hello";
        Assert.False(await noProviderVm.TranslateAsync());
        Assert.True(noProviderVm.IsError);
        Assert.True(noProviderVm.HasStatusSettingsTab);
        Assert.Equal(ProviderErrors.ProvidersTab, noProviderVm.StatusSettingsTab);
        noProviderVm.OpenSettingsForErrorCommand.Execute(null);
        Assert.Equal(ProviderErrors.ProvidersTab, openedTab);
    }

    [AvaloniaFact]
    public async Task QuickTranslateWindowShortcutsWorkForCopyTierAndEnterFallback()
    {
        // Process-wide Wayland capabilities leak between tests; with input synthesis available Enter would paste.
        LinuxSession.SetShellExtensionAvailable(false);
        LinuxSession.SetRemoteDesktopPortalAvailable(false);
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateTier = QualityTier.Standard,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator, history)
        {
            AutoRetranslateDelayMs = 0,
        };
        var copied = new List<string>();
        vm.CopyRequested += text => copied.Add(text);
        vm.TogglePinWindowCommand.Execute(null);

        var window = new QuickTranslateWindow(vm);
        window.Show();
        try
        {
            vm.LoadTrigger("Hello", IntPtr.Zero);
            for (var i = 0; i < 40 && (vm.IsBusy || string.IsNullOrEmpty(vm.OutputText)); i++)
                await Task.Delay(15, TestContext.Current.CancellationToken);

            var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            // Ctrl+3 switches to Best tier.
            window.KeyPressQwerty(PhysicalKey.Digit3, modifier);
            Assert.Equal(QualityTier.Best, vm.Tier);

            // Ctrl+Shift+C copies output.
            window.KeyPressQwerty(PhysicalKey.C, modifier | RawInputModifiers.Shift);
            Assert.Single(copied);

            // Bare Enter falls back to Copy when CanInsert is false (TargetWindow == 0).
            window.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(2, copied.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void QuickTranslatePageTryFormatAvaloniaHotkeyFormatsValidAndRejectsBareKeys()
    {
        Assert.True(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.T, KeyModifiers.Control | KeyModifiers.Alt, out var tCombo));
        Assert.Equal("Ctrl+Alt+T", tCombo);

        Assert.True(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.F9, KeyModifiers.Control | KeyModifiers.Shift, out var f9Combo));
        Assert.Equal("Ctrl+Shift+F9", f9Combo);

        Assert.False(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.T, KeyModifiers.None, out _));
    }

    [Fact]
    public async Task QuickTranslateDedicatedModelOverrideRoutesAndSwitchesBackToTiers()
    {
        var settings = new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "main", BaseUrl = "https://main.example/v1", Model = "main-std" },
                new ProviderConfig { Name = "fast", BaseUrl = "https://fast.example/v1", Model = "fast-default" },
            ],
            SourceLang = "en",
            TargetLang = "ru",
            StandardProvider = "main",
            StandardModel = "main-std",
            BestProvider = "main",
            BestModel = "main-best",
            QuickTranslateTier = QualityTier.Standard,
            QuickTranslateProvider = "fast",
            QuickTranslateModel = "fast-lite",
            QuickTranslateEffort = "none",
        };

        Assert.True(settings.HasQuickTranslateModelOverride);
        var quickRoute = settings.QuickTranslateRoute(QualityTier.Standard);
        Assert.Equal("fast", quickRoute.Provider);
        Assert.Equal("fast-lite", quickRoute.Model);
        Assert.Equal("none", quickRoute.Effort);

        var recorder = new RouteRecordingStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(recorder, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history)
        {
            AutoRetranslateDelayMs = 0,
        };

        Assert.True(vm.HasQuickModelOverride);
        Assert.True(vm.IsQuickModelTier);
        Assert.False(vm.IsStandardTier);
        Assert.Equal("fast-lite", vm.ModelLabel);

        vm.SourceText = "Hello";
        Assert.True(await vm.TranslateAsync());
        Assert.Equal("fast-lite", recorder.LastRoute?.Model);
        Assert.Equal("none", recorder.LastRoute?.Effort);

        // Switching to Best overrides Quick and routes through Best tier.
        vm.SelectBestTierCommand.Execute(null);
        Assert.False(vm.IsQuickModelTier);
        Assert.True(vm.IsBestTier);
        Assert.Equal("main-best", vm.ModelLabel);
        for (var i = 0; i < 40 && (vm.IsBusy || recorder.Calls < 2); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("main-best", recorder.LastRoute?.Model);

        // Switching back to Quick restores the dedicated model override.
        vm.SelectQuickModelTierCommand.Execute(null);
        Assert.True(vm.IsQuickModelTier);
        Assert.Equal("fast-lite", vm.ModelLabel);
        for (var i = 0; i < 40 && (vm.IsBusy || recorder.Calls < 3); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("fast-lite", recorder.LastRoute?.Model);

        // Picking an ad-hoc model from the flyout overrides for the session and retranslates immediately.
        vm.LoadModelMenu();
        var picked = Assert.Single(vm.ModelChoices, c => c.Model == "main-best");
        vm.PickModel(picked);
        Assert.Equal("main-best", vm.ModelLabel);
        Assert.False(vm.IsQuickModelTier);
        for (var i = 0; i < 40 && (vm.IsBusy || recorder.Calls < 4); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("main-best", recorder.LastRoute?.Model);
    }

    [Fact]
    public async Task LanguageRouteRulesRouteAutoDetectedLanguagesInQuickAndMainWindow()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "auto",
            TargetLang = "en",
            QuickTranslateTargetLang = "en",
            LanguageRouteRules =
            [
                new LanguageRouteRule { SourceIso = "ja", TargetIso = "en" },
                new LanguageRouteRule { SourceIso = AppSettings.AnyOtherLanguageIso, TargetIso = "ja" },
            ],
        };
        Assert.Equal("en", settings.ResolveLanguageRouteRule("ja"));
        Assert.Equal("ja", settings.ResolveLanguageRouteRule("fr"));
        Assert.Equal("ja", settings.ResolveLanguageRouteRule("ru"));
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);

        // Quick Translate: Cyrillic (ru) detected -> routed to ja even though default target is en.
        using var quickVm = new QuickTranslateViewModel(settingsService, coordinator, history)
        {
            AutoRetranslateDelayMs = 0,
        };
        quickVm.LoadTrigger("Привет, мир!", IntPtr.Zero);
        for (var i = 0; i < 40 && (quickVm.IsBusy || string.IsNullOrEmpty(quickVm.OutputText)); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("ja", quickVm.TargetSelected?.Iso);
        Assert.StartsWith("[ru->ja]", quickVm.OutputText);
        Assert.True(quickVm.HasRuleBadge);

        // Manual target selection in Quick Translate overrides the rule for that session and clears the badge.
        quickVm.TargetSelected = quickVm.TargetLanguages.First(l => l.Iso == "de");
        Assert.False(quickVm.HasRuleBadge);
        for (var i = 0; i < 40 && (quickVm.IsBusy || !quickVm.OutputText.StartsWith("[ru->de]")); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.StartsWith("[ru->de]", quickVm.OutputText);

        // Main window: Cyrillic (ru) detected with Source=auto -> routed to ja without overwriting settings.TargetLang.
        using var mainVm = new TranslateViewModel(
            settingsService, history, coordinator,
            new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
        mainVm.SourceSelected = mainVm.SourceLanguages.First(l => l.Iso == "auto");
        mainVm.TargetSelected = mainVm.TargetLanguages.First(l => l.Iso == "en");
        mainVm.InputText = "Привет, мир!";
        await mainVm.TranslateAsync();
        Assert.Equal("ja", mainVm.TargetSelected?.Iso);
        Assert.StartsWith("[ru->ja]", mainVm.OutputText);
        Assert.Equal("en", settings.TargetLang);

        // Main window: manual Target pick for the same text is respected (rule does not fight the user).
        mainVm.TargetSelected = mainVm.TargetLanguages.First(l => l.Iso == "de");
        await mainVm.TranslateAsync();
        Assert.Equal("de", mainVm.TargetSelected?.Iso);
        Assert.StartsWith("[ru->de]", mainVm.OutputText);

        // Disabled rule is skipped cleanly, and per-window scope toggles isolate Quick vs Main.
        settings.LanguageRulesInMainWindow = false;
        Assert.Null(settings.ResolveLanguageRouteRule("ru", isQuickTranslate: false));
        Assert.Equal("ja", settings.ResolveLanguageRouteRule("ru", isQuickTranslate: true));
        settings.LanguageRulesInMainWindow = true;
        settings.LanguageRulesInQuickTranslate = false;
        Assert.Null(settings.ResolveLanguageRouteRule("ru", isQuickTranslate: true));
        Assert.Equal("ja", settings.ResolveLanguageRouteRule("ru", isQuickTranslate: false));
        settings.LanguageRulesInQuickTranslate = true;
        settings.LanguageRouteRules[1].Enabled = false;
        Assert.Null(settings.ResolveLanguageRouteRule("ru", isQuickTranslate: true));
    }

    [Fact]
    public async Task QuickTranslatePinnedInsertKeepsWindowOpenAndPreserveSessionKeepsUserOverrides()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m-default", ExtraModels = ["m-custom"] }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateTier = QualityTier.Standard,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new RouteRecordingStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator, history)
        {
            AutoRetranslateDelayMs = 0,
        };

        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.InsertAsync = (_, _) => Task.FromResult(true);

        vm.LoadTrigger("First text", (IntPtr)111);
        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
        for (var i = 0; i < 40 && (vm.IsBusy || string.IsNullOrEmpty(vm.OutputText)); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);

        // Pin window and customize preset, tier, model, and manual source/target languages.
        vm.TogglePinWindowCommand.Execute(null);
        Assert.True(vm.IsPinned);

        // Insert while pinned keeps the window open and reports Pasted.
        await vm.InsertCommand.ExecuteAsync(null);
        Assert.Equal(0, closed);
        Assert.Equal(Loc.T("Quick_ToastPasted"), vm.Status);
        Assert.False(vm.IsError);

        var defaultPresetId = vm.SelectedPreset.Id;
        var nonDefaultPreset = vm.PresetChoices.First(p => p.Id != defaultPresetId);
        vm.SelectedPreset = nonDefaultPreset;
        vm.SelectBestTierCommand.Execute(null);
        vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "fr");
        vm.LoadModelMenu();
        var customModel = vm.ModelChoices.First(m => m.Model == "m-custom");
        vm.PickModel(customModel);
        for (var i = 0; i < 40 && (vm.IsBusy || !vm.OutputText.Contains("[m-custom]")); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        var callsBeforeReload = stub.Calls;

        // Reloading with preserveSession keeps pin, preset, tier, session model, and manual source/target.
        vm.LoadTrigger("Second text", (IntPtr)222, preserveSession: true);
        for (var i = 0; i < 40 && (vm.IsBusy || !vm.OutputText.Contains("Second text")); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);

        Assert.True(vm.IsPinned);
        Assert.Equal((IntPtr)222, vm.TargetWindow);
        Assert.Equal(nonDefaultPreset.Id, vm.SelectedPreset.Id);
        Assert.Equal(QualityTier.Best, vm.Tier);
        Assert.Equal("en", vm.SourceSelected?.Iso);
        Assert.Equal("fr", vm.TargetSelected?.Iso);
        Assert.True(stub.Calls > callsBeforeReload);
        Assert.Equal("m-custom", stub.LastRoute?.Model);
        Assert.Contains("Second text", vm.OutputText);

        // Unpinning restores close-on-Insert behavior.
        vm.TogglePinWindowCommand.Execute(null);
        await vm.InsertCommand.ExecuteAsync(null);
        Assert.Equal(1, closed);
    }

    [AvaloniaFact]
    public async Task QuickTranslateCoordinatorReusesPinnedWindowInPlaceAndRecreatesWhenUnpinned()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateTier = QualityTier.Standard,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var translationCoord = new TranslationCoordinator(stub, settings, history);

        var createdCount = 0;
        QuickTranslateWindow CreateWindow()
        {
            createdCount++;
            var vm = new QuickTranslateViewModel(settingsService, translationCoord, history)
            {
                AutoRetranslateDelayMs = 0,
            };
            return new QuickTranslateWindow(vm);
        }

        var coord = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService: null,
            createQuickTranslateWindow: CreateWindow,
            getClipboard: () => null,
            isClosed: () => false,
            openInMain: (_, _, _, _) => { },
            openSettings: _ => { });

        try
        {
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger("Hello one", (IntPtr)101, new Avalonia.PixelPoint(100, 100), FromDoubleCopy: false, TargetPid: 1001));
            var firstPopup = coord.QuickPopup;
            Assert.NotNull(firstPopup);
            Assert.Equal(1, createdCount);
            var firstVm = Assert.IsType<QuickTranslateViewModel>(firstPopup!.DataContext);
            for (var i = 0; i < 40 && (firstVm.IsBusy || string.IsNullOrEmpty(firstVm.OutputText)); i++)
                await Task.Delay(15, TestContext.Current.CancellationToken);

            // Pin window, move it to a custom location, and pick a non-default tier & target.
            firstVm.TogglePinWindowCommand.Execute(null);
            var pinnedPos = new Avalonia.PixelPoint(420, 260);
            firstPopup.Position = pinnedPos;
            firstVm.SelectBestTierCommand.Execute(null);
            firstVm.TargetSelected = firstVm.TargetLanguages.First(l => l.Iso == "de");
            for (var i = 0; i < 40 && firstVm.IsBusy; i++)
                await Task.Delay(15, TestContext.Current.CancellationToken);

            // Next trigger reuses the same pinned window in place without creating a new one.
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger("Hello two", (IntPtr)202, new Avalonia.PixelPoint(10, 10), FromDoubleCopy: false, TargetPid: 2002));
            Assert.Equal(1, createdCount);
            Assert.Same(firstPopup, coord.QuickPopup);
            Assert.True(firstVm.IsPinned);
            Assert.Equal(pinnedPos, firstPopup.Position);
            Assert.Equal(QualityTier.Best, firstVm.Tier);
            Assert.Equal("de", firstVm.TargetSelected?.Iso);
            Assert.Equal((IntPtr)202, firstVm.TargetWindow);
            for (var i = 0; i < 40 && (firstVm.IsBusy || !firstVm.OutputText.Contains("Hello two")); i++)
                await Task.Delay(15, TestContext.Current.CancellationToken);
            Assert.Contains("Hello two", firstVm.OutputText);

            // Tray trigger without clipboard also reuses the pinned window and clears old text.
            await coord.HandleTrayQuickTranslateAsync(fromClipboard: false);
            Assert.Equal(1, createdCount);
            Assert.Same(firstPopup, coord.QuickPopup);
            Assert.True(firstVm.IsPinned);
            Assert.Equal("", firstVm.SourceText);
            Assert.Equal("", firstVm.OutputText);
            Assert.Equal(QualityTier.Best, firstVm.Tier);

            // Once unpinned, the next trigger closes the old window and creates a fresh one.
            firstVm.TogglePinWindowCommand.Execute(null);
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger("Hello three", (IntPtr)303, new Avalonia.PixelPoint(120, 120), FromDoubleCopy: false, TargetPid: 3003));
            Assert.Equal(2, createdCount);
            Assert.NotNull(coord.QuickPopup);
            Assert.NotSame(firstPopup, coord.QuickPopup);
            var secondVm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
            Assert.False(secondVm.IsPinned);
        }
        finally
        {
            coord.CloseAll();
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslatePinByDefaultSettingPersistsAndStartsPopupPinned()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        using var http = new System.Net.Http.HttpClient();
        using var settingsVm = new SettingsViewModel(settingsService, http);

        Assert.False(settingsVm.QuickTranslatePinByDefault);
        Assert.False(settingsVm.IsDirty);

        settingsVm.QuickTranslatePinByDefault = true;
        Assert.True(settingsVm.IsDirty);
        settingsVm.SaveCommand.Execute(null);
        Assert.True(settings.QuickTranslatePinByDefault);

        var history = new History();
        var stub = new EchoTranslationStub();
        using var translationCoord = new TranslationCoordinator(stub, settings, history);

        var createdCount = 0;
        QuickTranslateWindow CreateWindow()
        {
            createdCount++;
            var vm = new QuickTranslateViewModel(settingsService, translationCoord, history)
            {
                AutoRetranslateDelayMs = 0,
            };
            return new QuickTranslateWindow(vm);
        }

        var coord = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService: null,
            createQuickTranslateWindow: CreateWindow,
            getClipboard: () => null,
            isClosed: () => false,
            openInMain: (_, _, _, _) => { },
            openSettings: _ => { });

        try
        {
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger("First", (IntPtr)10, new Avalonia.PixelPoint(50, 50), FromDoubleCopy: false));
            var popup = coord.QuickPopup;
            Assert.NotNull(popup);
            var vm = Assert.IsType<QuickTranslateViewModel>(popup!.DataContext);
            Assert.True(vm.IsPinned);

            // Second trigger reuses the default-pinned window automatically.
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger("Second", (IntPtr)20, new Avalonia.PixelPoint(200, 200), FromDoubleCopy: false));
            Assert.Equal(1, createdCount);
            Assert.Same(popup, coord.QuickPopup);
            Assert.True(vm.IsPinned);
        }
        finally
        {
            coord.CloseAll();
        }
    }

    [Fact]
    public async Task QuickTranslatePinnedPreserveSessionDoesNotCollapseToSameLanguageAfterLockDetectedOrSourceSwap()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateTargetLang = "ru",
            QuickTranslateFallbackLang = "en",
            QuickTranslateTier = QualityTier.Standard,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(settingsService, coordinator, history)
        {
            AutoRetranslateDelayMs = 0,
        };

        // 1. Russian input with default target=ru auto-flips target to en; LockDetected fixes Source=ru, Target=en.
        vm.LoadTrigger("Привет, как у тебя сегодня дела?", (IntPtr)11);
        for (var i = 0; i < 40 && (vm.IsBusy || string.IsNullOrEmpty(vm.OutputText)); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("en", vm.TargetSelected?.Iso);
        Assert.True(vm.CanLockDetected);

        vm.LockDetectedCommand.Execute(null);
        Assert.Equal("ru", vm.SourceSelected?.Iso);
        Assert.Equal("en", vm.TargetSelected?.Iso);

        // Next trigger in pinned session must keep ru -> en instead of resetting target to ru (ru -> ru).
        vm.LoadTrigger("Доброе утро, всё отлично!", (IntPtr)22, preserveSession: true);
        for (var i = 0; i < 40 && (vm.IsBusy || string.IsNullOrEmpty(vm.OutputText)); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("ru", vm.SourceSelected?.Iso);
        Assert.Equal("en", vm.TargetSelected?.Iso);
        Assert.Contains("Доброе утро", vm.OutputText);

        // 2. Picking Source equal to default Target auto-flips Target and must also survive preserveSession reload.
        vm.LoadTrigger("", (IntPtr)33, preserveSession: false);
        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
        vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "ru");
        Assert.Equal("ru", vm.SourceSelected?.Iso);
        Assert.Equal("en", vm.TargetSelected?.Iso);

        vm.LoadTrigger("Ещё один текст", (IntPtr)44, preserveSession: true);
        for (var i = 0; i < 40 && (vm.IsBusy || string.IsNullOrEmpty(vm.OutputText)); i++)
            await Task.Delay(15, TestContext.Current.CancellationToken);
        Assert.Equal("ru", vm.SourceSelected?.Iso);
        Assert.Equal("en", vm.TargetSelected?.Iso);
        Assert.Contains("Ещё один текст", vm.OutputText);
    }

    sealed class RouteRecordingStub : StubTranslationProvider, ITranslationProvider
    {
        public int Calls { get; private set; }
        public ProviderRoute? LastRoute { get; private set; }

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            Calls++;
            LastRoute = null;
            await Task.Yield();
            yield return $"[{tier}] {text}";
            onCut?.Invoke(false);
        }

        public async IAsyncEnumerable<string> TranslateWithRouteAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ProviderRoute routeOverride,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            Calls++;
            LastRoute = routeOverride;
            await Task.Yield();
            yield return $"[{routeOverride.Model}] {text}";
            onCut?.Invoke(false);
        }
    }

    sealed class GatedTranslationStub(TaskCompletionSource started, TaskCompletionSource release) : StubTranslationProvider
    {
        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            yield return "Hallo";
            onCut?.Invoke(false);
        }
    }

    sealed class TranslitBillingStub : StubTranslationProvider
    {
        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(100, 100, Estimated: false));
            yield return "こんにちは";
            onCut?.Invoke(false);
        }

        public override Task<string> TransliterationAsync(string text, string language,
            CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            onUsage?.Invoke(new TokenUsage(500, 500, Estimated: false));
            return Task.FromResult("konnichiwa");
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateTranslitBillingSessionOverrideAndPinnedEmptyClipboardPreserve()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-qt-extra-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var providerConfig = new ProviderConfig
            {
                Name = "p",
                BaseUrl = "https://api.example.com/v1",
                ApiKey = "k",
                Model = "std-model",
                ExtraModels = ["basic-model", "alt-model"],
            };
            providerConfig.SetPrice("std-model", 0, 0);
            providerConfig.SetPrice("basic-model", 10.0, 20.0);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ja",
                QuickTranslateTargetLang = "ja",
                Transliteration = true,
                BasicModel = "basic-model",
                Providers = [providerConfig],
            };
            var svc = new SettingsService(settings);
            using var history = new History(dir);
            var stub = new TranslitBillingStub();
            using var coordinator = new TranslationCoordinator(stub, settings, history);

            // 1. Transliteration bills tokens/cost onto the Quick Translate history entry.
            using (var vm = new QuickTranslateViewModel(svc, coordinator, history) { AutoRetranslateDelayMs = 0 })
            {
                vm.SourceText = "hello";
                Assert.True(await vm.TranslateAsync());
                for (var i = 0; i < 40 && string.IsNullOrEmpty(vm.TranslitTarget); i++)
                    await Task.Delay(20, TestContext.Current.CancellationToken);
                Assert.Equal("konnichiwa", vm.TranslitTarget);
                Assert.Single(history.Entries);
                Assert.True(history.Entries[0].Cost > 0, "Expected transliteration cost to be billed on history entry");

                // 2. Picking a session model override refreshes ModelLabel and updates when settings change.
                vm.LoadModelMenu();
                vm.PickModel(vm.ModelChoices.Single(c => c.Model == "alt-model"));
                Assert.Contains("alt-model", vm.ModelLabel);
                providerConfig.Model = "std-model-v2";
                vm.SelectStandardTierCommand.Execute(null);
                Assert.Contains("std-model-v2", vm.ModelLabel);
            }

            // 3. Pinned popup preserves existing text when tray "fromClipboard: true" finds empty clipboard.
            var emptyClipWindow = new Avalonia.Controls.Window();
            var qtCoord = new QuickTranslateCoordinator(
                svc,
                hotkeyService: null,
                createQuickTranslateWindow: () =>
                {
                    var vm = new QuickTranslateViewModel(svc, coordinator, history) { AutoRetranslateDelayMs = 0 };
                    return new QuickTranslateWindow(vm);
                },
                getClipboard: () => emptyClipWindow.Clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _) => { },
                openSettings: _ => { });

            try
            {
                await qtCoord.HandleQuickTranslateAsync(new QuickTranslateTrigger(
                    "Keep me", (IntPtr)1, new Avalonia.PixelPoint(100, 100), FromDoubleCopy: false));
                var popup = qtCoord.QuickPopup!;
                var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
                for (var i = 0; i < 40 && (vm.IsBusy || string.IsNullOrEmpty(vm.OutputText)); i++)
                    await Task.Delay(15, TestContext.Current.CancellationToken);

                vm.TogglePinWindowCommand.Execute(null);
                Assert.True(vm.IsPinned);
                var prevOutput = vm.OutputText;

                // Tray trigger fromClipboard=true with empty clipboard must preserve pinned text.
                await qtCoord.HandleTrayQuickTranslateAsync(fromClipboard: true);
                Assert.Same(popup, qtCoord.QuickPopup);
                Assert.Equal("Keep me", vm.SourceText);
                Assert.Equal(prevOutput, vm.OutputText);
            }
            finally
            {
                qtCoord.CloseAll();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class BlockingQuickCoordinatorProvider(
        TaskCompletionSource started,
        TaskCompletionSource release,
        Action onCancel) : StubTranslationProvider
    {
        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            started.TrySetResult();
            try
            {
                await release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                    onCancel();
                throw;
            }
            yield return "hallo";
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateCoordinatorIsIsolatedFromMainWindow()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mainCancelled = false;

        var provider = new BlockingQuickCoordinatorProvider(started, release, () => mainCancelled = true);
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "de",
        };
        using var services = new ServiceCollection()
            .AddHakata()
            .AddSingleton<ITranslationProvider>(provider)
            .AddSingleton(new SettingsService(settings))
            .BuildServiceProvider();

        var mainVm = services.GetRequiredService<TranslateViewModel>();
        var qtFactory = services.GetRequiredService<Func<QuickTranslateWindow>>();

        mainVm.InputText = "hello";
        var mainTask = mainVm.TranslateCommand.ExecuteAsync(null);
        await started.Task;

        var qtWin = qtFactory();
        var qtVm = Assert.IsType<QuickTranslateViewModel>(qtWin.DataContext);
        qtVm.CancelCommand.Execute(null);
        qtVm.Dispose();
        qtWin.Close();

        Assert.False(mainCancelled);
        Assert.True(mainVm.IsBusy);

        release.TrySetResult();
        await mainTask;
        Assert.Equal("hallo", mainVm.OutputText);
    }

    [Fact]
    public void DoubleCtrlCRequiresSameForegroundWindowAndDetectsDifferentSecondCopy()
    {
        var tracker = new DoubleCtrlCTracker();
        var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var browserHwnd = new IntPtr(0x1001);
        var terminalHwnd = new IntPtr(0x2002);

        // Press #1 in browser, Press #2 in terminal within window -> must NOT trigger.
        Assert.False(tracker.OnPress(10, browserHwnd, t0, out _, out _));
        Assert.False(tracker.OnPress(11, terminalHwnd, t0 + TimeSpan.FromMilliseconds(250), out _, out _));

        // Second press in the same terminal window DOES trigger and reports sequence at press #2.
        Assert.True(tracker.OnPress(12, terminalHwnd, t0 + TimeSpan.FromMilliseconds(500), out var seqBeforeFirst, out var seqAtSecond));
        Assert.Equal(11u, seqBeforeFirst);
        Assert.Equal(12u, seqAtSecond);

        // DoubleCopyDetector hash snapshot + SeedCopy distinguishes same vs different text.
        var detector = new DoubleCopyDetector();
        Assert.False(detector.OnClipboardText("first", t0));
        Assert.True(detector.TryCopyLastHash(t0 + TimeSpan.FromMilliseconds(200), out var firstHash));
        Assert.NotNull(firstHash);
        try
        {
            var sameHash = SHA256.HashData(Encoding.UTF8.GetBytes("first"));
            var diffHash = SHA256.HashData(Encoding.UTF8.GetBytes("second"));
            Assert.True(CryptographicOperations.FixedTimeEquals(firstHash, sameHash));
            Assert.False(CryptographicOperations.FixedTimeEquals(firstHash, diffHash));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(firstHash);
        }

        // SeedCopy clears suppression and makes the new text the baseline for a subsequent double-copy.
        detector.SuppressFor(TimeSpan.FromMilliseconds(600), t0 + TimeSpan.FromMilliseconds(200));
        detector.SeedCopy("second", t0 + TimeSpan.FromMilliseconds(250));
        Assert.True(detector.OnClipboardText("second", t0 + TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void Windows_CopyShortcuts()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Raw keyboard input is Windows-only");
            return;
        }

        Assert.True(Win32Input.IsCopyShortcut(Win32Input.VK_C, ctrl: true, shift: false, altOrWin: false));
        Assert.True(Win32Input.IsCopyShortcut(Win32Input.VK_C, ctrl: true, shift: true, altOrWin: false));
        Assert.True(Win32Input.IsCopyShortcut(Win32Input.VK_INSERT, ctrl: true, shift: false, altOrWin: false));

        Assert.False(Win32Input.IsCopyShortcut(Win32Input.VK_C, ctrl: false, shift: false, altOrWin: false));
        Assert.False(Win32Input.IsCopyShortcut(Win32Input.VK_C, ctrl: true, shift: false, altOrWin: true));
        Assert.False(Win32Input.IsCopyShortcut(Win32Input.VK_INSERT, ctrl: false, shift: true, altOrWin: false)); // paste
        Assert.False(Win32Input.IsCopyShortcut(Win32Input.VK_INSERT, ctrl: true, shift: true, altOrWin: false));
    }

    [AvaloniaFact]
    public async Task Windows_OnlyDoubleCtrlCOpensQuickTranslate_NotTheSameTextWrittenTwice()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Raw keyboard input is Windows-only");
            return;
        }

        var window = new Avalonia.Controls.Window();
        window.Show();
        using var service = new GlobalHotkeyService(new SettingsService(new AppSettings { DoubleCopyEnabled = true }));
        // Attach needs a native window, which headless tests do not have.
        typeof(GlobalHotkeyService).GetField("hostWindow", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, window);
        var opened = new List<string>();
        service.QuickTranslateRequested += trigger => opened.Add(trigger.Text);

        try
        {
            // An app writes the same text twice, or Ctrl+C is held: no second key press.
            await window.Clipboard!.SetTextAsync("same");
            await service.HandleClipboardUpdateAsync();
            await Task.Delay(150, TestContext.Current.CancellationToken);
            await service.HandleClipboardUpdateAsync();
            Assert.Empty(opened);
            // The second press still needs the first text, or it would open for another one.
            var detector = (DoubleCopyDetector)typeof(GlobalHotkeyService)
                .GetField("doubleCopy", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
            Assert.True(detector.TryCopyLastHash(DateTimeOffset.UtcNow, out _));

            var seqBeforeFirst = Win32Input.GetClipboardSequenceNumber() - 1;
            Task PressSecondTimeAsync(string firstText) => service.HandleDoubleCtrlCAsync(seqBeforeFirst, seqBeforeFirst,
                SHA256.HashData(Encoding.UTF8.GetBytes(firstText)), Win32Input.GetForegroundWindow(), 0, default);

            await PressSecondTimeAsync("same");
            Assert.Equal(["same"], opened);

            // Another text on the second press counts as the first copy, so one more press is enough.
            await PressSecondTimeAsync("other");
            Assert.Equal(["same"], opened);
            var tracker = (DoubleCtrlCTracker)typeof(GlobalHotkeyService)
                .GetField("ctrlCTracker", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
            Assert.True(tracker.OnPress(seqBeforeFirst + 1, Win32Input.GetForegroundWindow(),
                DateTimeOffset.UtcNow.AddMilliseconds(200), out _, out _));
        }
        finally
        {
            window.Close();
        }
    }

    sealed class LedgerRegressionProvider : StubTranslationProvider
    {
        public string Mode { get; set; } = "normal";

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            onUsage?.Invoke(new TokenUsage(10, 5, Estimated: false));
            return Task.FromResult(Mode == "same" ? "en" : "fr");
        }

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(100, 50, Estimated: false));
            yield return $"[{from}->{to}] {text}";
            onCut?.Invoke(false);
        }

        public override Task<string> TransliterationAsync(string text, string language,
            CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            onUsage?.Invoke(new TokenUsage(20, 10, Estimated: false));
            return Task.FromResult("translit");
        }
    }

    sealed class PricedSpeechStub(double cost) : ISpeechProvider
    {
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("");

        public Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct) =>
            Task.FromResult((Wav.FromPcm(new byte[1600], 16000, 1, 16), "audio/wav", cost));
    }

    sealed class MultiChunkQuickStub(bool includeTranslit = false) : StubTranslationProvider
    {
        public int TranslitCalls { get; private set; }

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ChunkContext context,
            [EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return $"C{context.Index + 1}:{text}";
            onCut?.Invoke(false);
        }

        public override Task<string> TransliterationAsync(string text, string language,
            CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            TranslitCalls++;
            return Task.FromResult(includeTranslit ? "romanized-fallback" : "");
        }
    }

    [Fact]
    public async Task QuickTranslateSharedLedgerPreservesUsageAndCostAcrossDisposeAndUnsavedRuns()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-bug02-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "auto",
                TargetLang = "en",
                QuickTranslateTargetLang = "en",
                QuickTranslateFallbackLang = "en",
                InputPricePerMTok = 10.0,
                OutputPricePerMTok = 20.0,
                Transliteration = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            var settingsSvc = new SettingsService(settings);
            using var history = new History(dir);
            var provider = new LedgerRegressionProvider();
            var speechStub = new PricedSpeechStub(0.005);
            var player = new FakePlayer();

            // 1. Unsaved secret run + SameLanguageException detect + Speak with null entry before Dispose().
            using (var qtCoord = new TranslationCoordinator(provider, settings, history))
            using (var qvm = new QuickTranslateViewModel(settingsSvc, qtCoord, history, speechStub, player))
            {
                qvm.AutoRetranslateDelayMs = 0;
                qvm.LoadTrigger("sk-proj-AbCdEfGhIjKlMnOpQrStUvWxYz1234567890", IntPtr.Zero);
                Assert.True(qvm.IsSecretBlocked);
                await qvm.TranslateAnywayCommand.ExecuteAsync(null); // saveToHistory: false (detect 10/5 + translate 100/50)
                Assert.Empty(history.Entries);

                // Speak when lastEntry is null (with clean non-secret output) -> cost 0.005 lands on shared ledger.
                qvm.OutputText = "bonjour";
                await qvm.Speak!.ToggleCommand.ExecuteAsync(null);
                await qtCoord.UntilIdleAsync();

                // SameLanguageException after DetectAsync (10/5) also stays on ledger.
                provider.Mode = "same";
                qvm.TargetSelected = qvm.TargetLanguages.First(l => l.Iso == "en");
                qvm.SourceText = "ok";
                Assert.False(await qvm.TranslateAsync());
                Assert.Empty(history.Entries);
            }

            // 2. Next persisted translation on a separate coordinator sharing the ledger absorbs all pending usage + cost.
            provider.Mode = "normal";
            using var mainCoord = new TranslationCoordinator(provider, settings, history);
            var outcome = await mainCoord.TranslateAsync("ok", "auto", "en", QualityTier.Standard, _ => { });

            Assert.Single(history.Entries);
            // Detect (10+10+10=30, 5+5+5=15) across TranslateAnyway (saveToHistory:false), SameLanguageException, and final run + Final (100, 50) = 130 prompt, 65 completion.
            Assert.Equal(130, outcome.Entry.PromptTokens);
            Assert.Equal(65, outcome.Entry.CompletionTokens);
            // Token cost = (130*10 + 65*20)/1e6 = 0.0026, plus Speak 0.005 = 0.0076.
            Assert.True(Math.Abs(outcome.Entry.Cost - 0.0076) < 1e-9, $"Expected 0.0076, got {outcome.Entry.Cost}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GlobalHotkeyHasObservedClipboardSinceRejectsStaleAndAcceptsNewerSeq()
    {
        Assert.False(GlobalHotkeyService.HasObservedClipboardSince(false, 105u, 100u));
        Assert.False(GlobalHotkeyService.HasObservedClipboardSince(true, 100u, 100u));
        Assert.False(GlobalHotkeyService.HasObservedClipboardSince(true, 99u, 100u));
        Assert.True(GlobalHotkeyService.HasObservedClipboardSince(true, 101u, 100u));

        // Unsigned 32-bit wrap-around ordering.
        Assert.True(GlobalHotkeyService.HasObservedClipboardSince(true, 1u, uint.MaxValue));
        Assert.False(GlobalHotkeyService.HasObservedClipboardSince(true, uint.MaxValue, 1u));
    }

    [AvaloniaFact]
    public async Task QuickTranslateCoordinatorTrayAndOwnWindowTriggerCancelHeadlessPasteResult()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateAction = QuickTranslateAction.PasteResult,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledCount = 0;
        var provider = new BlockingQuickCoordinatorProvider(started, release, () => Interlocked.Increment(ref cancelledCount));
        using var translationCoord = new TranslationCoordinator(provider, settings, history);
        using var hotkeyService = new GlobalHotkeyService(settingsService);
        var clipHost = new Avalonia.Controls.Window();
        clipHost.Show();
        var clipboard = clipHost.Clipboard!;

        var coord = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history)
            {
                AutoRetranslateDelayMs = 0,
            }),
            () => clipboard,
            isClosed: () => false,
            openInMain: (_, _, _, _) => { },
            openSettings: _ => { });

        try
        {
            // BUG-06: Tray trigger cancels active headless PasteResult VM and opens clean popup without fallback overwrite.
            var headlessTask = coord.HandleQuickTranslateAsync(
                new QuickTranslateTrigger("Hello world", new IntPtr(0x1234), new Avalonia.PixelPoint(100, 100), FromDoubleCopy: false, TargetPid: 100));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            await coord.HandleTrayQuickTranslateAsync(fromClipboard: false);
            await headlessTask;
            Assert.Equal(1, Volatile.Read(ref cancelledCount));
            Assert.NotNull(coord.QuickPopup);
            var trayVm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
            Assert.Equal("", trayVm.SourceText);

            // UX-11: Own-window hotkey trigger cancels active headless PasteResult VM and activates pinned popup without overwriting it.
            trayVm.TogglePinWindowCommand.Execute(null);
            trayVm.SourceText = "Pinned text";
            var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled2 = 0;
            var provider2 = new BlockingQuickCoordinatorProvider(started2, release2, () => Interlocked.Increment(ref cancelled2));
            using var translationCoord2 = new TranslationCoordinator(provider2, settings, history);
            var coord2 = new QuickTranslateCoordinator(
                settingsService,
                hotkeyService,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord2, history)
                {
                    AutoRetranslateDelayMs = 0,
                }),
                () => clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _) => { },
                openSettings: _ => { });
            try
            {
                await coord2.HandleTrayQuickTranslateAsync(fromClipboard: false);
                var pinnedVm = Assert.IsType<QuickTranslateViewModel>(coord2.QuickPopup!.DataContext);
                pinnedVm.TogglePinWindowCommand.Execute(null);
                pinnedVm.SourceText = "Keep pinned";

                var headless2 = coord2.HandleQuickTranslateAsync(
                    new QuickTranslateTrigger("Other", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 200));
                await started2.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                await coord2.HandleQuickTranslateAsync(new QuickTranslateTrigger("", IntPtr.Zero, default, FromDoubleCopy: false));
                await headless2;

                Assert.Equal(1, Volatile.Read(ref cancelled2));
                Assert.Equal("Keep pinned", pinnedVm.SourceText);
            }
            finally
            {
                release2.TrySetResult();
                coord2.CloseAll();
            }
        }
        finally
        {
            release.TrySetResult();
            coord.CloseAll();
            clipHost.Close();
        }
    }

    [AvaloniaFact]
    public async Task PasteToWindowAsyncHonorsCancellationAndSupersededPasteResultSkipsPaste()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateAction = QuickTranslateAction.PasteResult,
        };
        var settingsService = new SettingsService(settings);
        using var hotkeyService = new GlobalHotkeyService(settingsService);

        var clipHost = new Avalonia.Controls.Window();
        clipHost.Show();
        try
        {
            var clipboard = clipHost.Clipboard!;
            await clipboard.SetTextAsync("sentinel");

            // 1. Pre-cancelled token returns false before writing clipboard.
            using var preCts = new CancellationTokenSource();
            preCts.Cancel();
            Assert.False(await hotkeyService.PasteToWindowAsync(IntPtr.Zero, "hello", clipboard, ct: preCts.Token));
            Assert.Equal("sentinel", await clipboard.TryGetTextAsync());

            // 2. Cancelled mid-retry stops TrySetClipboardTextAsync immediately without writing sensitive fallback.
            using var midCts = new CancellationTokenSource();
            var retryCount = 0;
            Assert.False(await GlobalHotkeyService.TrySetClipboardTextAsync(
                clipboard, "secret-value", sensitive: true, IntPtr.Zero,
                setSensitive: (_, _) =>
                {
                    retryCount++;
                    midCts.Cancel();
                    return false;
                },
                ct: midCts.Token));
            Assert.Equal(1, retryCount);
            Assert.Equal("sentinel", await clipboard.TryGetTextAsync());

            // 3. Superseded PasteResult does not overwrite clipboard/paste or open fallback popup.
            var history = new History();
            var transStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new BlockingQuickCoordinatorProvider(transStarted, transRelease, () => { });
            using var translationCoord = new TranslationCoordinator(provider, settings, history);
            var coord = new QuickTranslateCoordinator(
                settingsService,
                hotkeyService,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history)
                {
                    AutoRetranslateDelayMs = 0,
                }),
                () => clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _) => { },
                openSettings: _ => { });
            try
            {
                var first = coord.HandleQuickTranslateAsync(
                    new QuickTranslateTrigger("First", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 111));
                await transStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                // Supersede with a tray trigger before translation finishes; release translation after.
                await coord.HandleTrayQuickTranslateAsync(fromClipboard: false);
                transRelease.TrySetResult();
                await first;
                Assert.Equal("sentinel", await clipboard.TryGetTextAsync());
                Assert.NotNull(coord.QuickPopup);
                Assert.Equal("", Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext).SourceText);
            }
            finally
            {
                transRelease.TrySetResult();
                coord.CloseAll();
            }
        }
        finally
        {
            clipHost.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateTrayEmptyClipboardPreservesTargetPidAndClearsError()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        using var translationCoord = new TranslationCoordinator(new EchoTranslationStub(), settings, history);
        var clipHost = new Avalonia.Controls.Window();
        clipHost.Show();
        var emptyClip = clipHost.Clipboard!;
        await emptyClip.ClearAsync();

        var coord = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService: null,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history)
            {
                AutoRetranslateDelayMs = 0,
            }),
            () => emptyClip,
            isClosed: () => false,
            openInMain: (_, _, _, _) => { },
            openSettings: _ => { });

        try
        {
            await coord.HandleQuickTranslateAsync(
                new QuickTranslateTrigger("Keep", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 4321));
            var vm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
            vm.TogglePinWindowCommand.Execute(null);
            vm.Status = "Previous failure";
            vm.IsError = true;

            await coord.HandleTrayQuickTranslateAsync(fromClipboard: true);

            Assert.Equal(Loc.T("Quick_ClipboardEmpty"), vm.Status);
            Assert.False(vm.IsError);
            var pidField = typeof(QuickTranslateCoordinator).GetField("quickTargetPid",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.Equal(4321u, (uint)pidField.GetValue(coord)!);
        }
        finally
        {
            coord.CloseAll();
            clipHost.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateCoordinatorWhenIdleAwaitsSupersededHeadlessAndPasteTasks()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
            QuickTranslateAction = QuickTranslateAction.PasteResult,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        using var hotkeyService = new GlobalHotkeyService(settingsService);
        var clipHost = new Avalonia.Controls.Window();
        clipHost.Show();

        try
        {
            // 1. Superseded headless VM is awaited by WhenIdleAsync().
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new BlockingQuickCoordinatorProvider(started, release, () => { });
            using var translationCoord = new TranslationCoordinator(provider, settings, history);
            var clipboard = clipHost.Clipboard!;
            var coord = new QuickTranslateCoordinator(
                settingsService,
                hotkeyService,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history)
                {
                    AutoRetranslateDelayMs = 0,
                }),
                () => clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _) => { },
                openSettings: _ => { });

            try
            {
                var headlessTask = coord.HandleQuickTranslateAsync(
                    new QuickTranslateTrigger("Hello", new IntPtr(0x1234), default, FromDoubleCopy: false, TargetPid: 100));
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                await coord.HandleTrayQuickTranslateAsync(fromClipboard: false);
                var idleAfterSupersede = coord.WhenIdleAsync();
                Assert.False(idleAfterSupersede.IsCompleted);

                release.TrySetResult();
                await headlessTask;
                await WithTimeout(idleAfterSupersede, "BUG-21: WhenIdleAsync awaits superseded headless VM");
            }
            finally
            {
                release.TrySetResult();
                coord.CloseAll();
            }

            // 2. Closing popup with in-flight translation + PasteToWindowAsync from popup InsertAsync are tracked by WhenIdleAsync().
            using var echoCoord = new TranslationCoordinator(new EchoTranslationStub(), settings, history);
            settings.QuickTranslateAction = QuickTranslateAction.ShowPopup;
            var coord2 = new QuickTranslateCoordinator(
                settingsService,
                hotkeyService,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, echoCoord, history)
                {
                    AutoRetranslateDelayMs = 0,
                }),
                () => clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _) => { },
                openSettings: _ => { });

            try
            {
                await coord2.HandleQuickTranslateAsync(new QuickTranslateTrigger("Hello", IntPtr.Zero, default, FromDoubleCopy: false));
                var vm = Assert.IsType<QuickTranslateViewModel>(coord2.QuickPopup!.DataContext);
                for (var i = 0; i < 40 && (vm.IsBusy || !vm.HasOutput); i++)
                    await Task.Delay(15, TestContext.Current.CancellationToken);

                Assert.True(await vm.InsertAsync!(IntPtr.Zero, vm.OutputText));
                await WithTimeout(coord2.WhenIdleAsync(), "BUG-21: WhenIdleAsync awaits PasteToWindowAsync");
            }
            finally
            {
                coord2.CloseAll();
            }

            // 3. Direct popup.Close() while translation is in flight tracks vm.WhenIdleAsync().
            var started3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider3 = new BlockingQuickCoordinatorProvider(started3, release3, () => { });
            using var coordTrans3 = new TranslationCoordinator(provider3, settings, history);
            var coord3 = new QuickTranslateCoordinator(
                settingsService,
                hotkeyService,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, coordTrans3, history)
                {
                    AutoRetranslateDelayMs = 0,
                }),
                () => clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _) => { },
                openSettings: _ => { });

            try
            {
                await coord3.HandleQuickTranslateAsync(new QuickTranslateTrigger("Hello direct close", IntPtr.Zero, default, FromDoubleCopy: false));
                await started3.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                coord3.QuickPopup!.Close();
                var idleAfterDirectClose = coord3.WhenIdleAsync();
                Assert.False(idleAfterDirectClose.IsCompleted);

                release3.TrySetResult();
                await WithTimeout(idleAfterDirectClose, "WhenIdleAsync awaits popup after direct Close()");
            }
            finally
            {
                release3.TrySetResult();
                coord3.CloseAll();
            }
        }
        finally
        {
            clipHost.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickTranslateChunkProgressAndFallbackPopupCollapseAndTranslit()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-ux01-06-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ja",
                QuickTranslateTargetLang = "ja",
                Transliteration = true,
                QuickTranslateAction = QuickTranslateAction.PasteResult,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.com/v1", Model = "m" }],
            };
            var settingsSvc = new SettingsService(settings);
            using var history = new History(dir);
            var chunkStub = new MultiChunkQuickStub(includeTranslit: true);
            using var coordinator = new TranslationCoordinator(chunkStub, settings, history)
            {
                ChunkThreshold = 20,
                MaxChunkChars = 20,
            };

            // 1. UX-01: Multi-chunk progress updates Status and invokes ChunkProgressChanged.
            using (var vm = new QuickTranslateViewModel(settingsSvc, coordinator, history) { AutoRetranslateDelayMs = 0 })
            {
                var progress = new List<(int Current, int Total)>();
                var sawChunkStatus = false;
                vm.ChunkProgressChanged += (c, t) =>
                {
                    progress.Add((c, t));
                    if (vm.Status == Loc.T("VM_Translate_TranslatingChunk", c, t))
                        sawChunkStatus = true;
                };
                vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
                vm.SourceText = "First chunk here.\n\nSecond chunk here.\n\nThird chunk.";
                Assert.True(await vm.TranslateAsync());
                Assert.Equal([(1, 3), (2, 3), (3, 3)], progress);
                Assert.True(sawChunkStatus);
            }

            // 2. UX-06: PasteResult fallback to a new popup collapses long source and runs transliteration.
            using var hotkeyService = new GlobalHotkeyService(settingsSvc);
            var clipHost = new Avalonia.Controls.Window();
            clipHost.Show();
            var clipboard = clipHost.Clipboard!;
            var coord = new QuickTranslateCoordinator(
                settingsSvc,
                hotkeyService,
                () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsSvc, coordinator, history)
                {
                    AutoRetranslateDelayMs = 0,
                }),
                () => clipboard,
                isClosed: () => false,
                openInMain: (_, _, _, _, _, _, _, _) => { },
                openSettings: _ => { },
                isMacOsAccessibilityGrantedOverride: () => true);
            try
            {
                var longSource = "Первый длинный абзац для проверки запасного окна.\n\nВторой длинный абзац для проверки запасного окна.";
                Assert.True(longSource.Length > 70);
                // Non-existent HWND + dead PID causes PasteToWindowAsync to fail and fall back to popup.
                await coord.HandleQuickTranslateAsync(
                    new QuickTranslateTrigger(longSource, new IntPtr(0x123456), default, FromDoubleCopy: false, TargetPid: uint.MaxValue));

                Assert.NotNull(coord.QuickPopup);
                var fallbackVm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
                Assert.True(fallbackVm.IsSourceCollapsed);
                for (var i = 0; i < 40 && string.IsNullOrEmpty(fallbackVm.TranslitTarget); i++)
                    await Task.Delay(20, TestContext.Current.CancellationToken);
                Assert.Equal("romanized-fallback", fallbackVm.TranslitTarget);
                Assert.True(chunkStub.TranslitCalls >= 1);
            }
            finally
            {
                coord.CloseAll();
                clipHost.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void GlobalHotkeyService_DualHotkeyFailure_JoinsBothErrorsAndDetachesFailedX11ContextBackend()
    {
        var mainBackend = new LinuxX11Tests.FakeX11Backend { GrabResult = false };
        var ctxBackend1 = new LinuxX11Tests.FakeX11Backend { GrabResult = false };
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            GlobalHotkeyEnabled = true,
            GlobalHotkey = "Ctrl+Alt+T",
            ContextHotkey = "Ctrl+Alt+J",
        };
        var host = new Window { Width = 200, Height = 120 };
        host.Show();
        try
        {
            var created = 0;
            using var service = new GlobalHotkeyService(
                new SettingsService(settings),
                macOsPermissions: null,
                isNativeWaylandOverride: () => false,
                createWaylandDataControl: null,
                createPortalClient: null,
                desktopIntegration: null,
                shellBridge: null,
                createX11Backend: () => created++ == 0 ? mainBackend : ctxBackend1,
                isX11Override: () => true);

            service.Attach(host);
            Assert.NotNull(service.RegistrationError);
            Assert.Contains("Ctrl+Alt+T", service.RegistrationError);
            Assert.Contains("Ctrl+Alt+J", service.RegistrationError);
            Assert.True(ctxBackend1.Disposed);

            // Successful grab keeps context backend alive; invalid ContextHotkey detaches it cleanly.
            var mainBackend2 = new LinuxX11Tests.FakeX11Backend { GrabResult = true };
            var ctxBackend2 = new LinuxX11Tests.FakeX11Backend { GrabResult = true };
            var created2 = 0;
            using var service2 = new GlobalHotkeyService(
                new SettingsService(settings),
                macOsPermissions: null,
                isNativeWaylandOverride: () => false,
                createWaylandDataControl: null,
                createPortalClient: null,
                desktopIntegration: null,
                shellBridge: null,
                createX11Backend: () => created2++ == 0 ? mainBackend2 : ctxBackend2,
                isX11Override: () => true);

            service2.Attach(host);
            Assert.Null(service2.RegistrationError);
            Assert.False(ctxBackend2.Disposed);

            settings.ContextHotkey = "NotAValidShortcut";
            service2.ApplySettings();
            Assert.True(ctxBackend2.Disposed);
            Assert.False(string.IsNullOrWhiteSpace(service2.RegistrationError));
        }
        finally
        {
            host.Close();
        }
    }
}
