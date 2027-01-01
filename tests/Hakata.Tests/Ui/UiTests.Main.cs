using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Main;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata;

public partial class UiTests
{
    [AvaloniaFact]
    public void MainWindowLanguagePickersAndSwapWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var bar = main.FindControl<TranslationOptionsBar>("OptionsBarView")!;
                var sourceBox = bar.FindControl<LanguagePicker>("SourceBox")!;
                var targetBox = bar.FindControl<LanguagePicker>("TargetBox")!;
                var swapBtn = VisualExtensions.GetVisualDescendants(bar)
                    .OfType<IconButton>()
                    .First(b => b.Icon == Material.Icons.MaterialIconKind.ArrowLeftRight);

                var en = main.ViewModel.SourceLanguages.First(l => l.Iso == "en");
                var de = main.ViewModel.TargetLanguages.First(l => l.Iso == "de");
                sourceBox.SelectedItem = en;
                targetBox.SelectedItem = de;
                Pump(6);

                Assert.Equal("en", main.ViewModel.SourceSelected?.Iso);
                Assert.Equal("de", main.ViewModel.TargetSelected?.Iso);

                Assert.True(swapBtn.Command!.CanExecute(swapBtn.CommandParameter));
                swapBtn.Command.Execute(swapBtn.CommandParameter);
                Pump(6);

                Assert.Equal("de", main.ViewModel.SourceSelected?.Iso);
                Assert.Equal("en", main.ViewModel.TargetSelected?.Iso);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [AvaloniaFact]
    public void MainWindowWorkspaceSecretBannerAndFooterControlsWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var workspace = main.FindControl<TranslationWorkspace>("WorkspaceView")!;
                var footer = main.FindControl<MainFooter>("FooterView")!;
                var inputBox = workspace.FindControl<TextBox>("InputBox")!;
                var inputHint = workspace.FindControl<TextBlock>("InputHint")!;
                var secretBanner = workspace.FindControl<Border>("SecretWarningBanner")!;
                var clearSecretBtn = workspace.FindControl<Button>("ClearSecretButton")!;
                var translateBtn = footer.FindControl<IconButton>("TranslateButton")!;
                var charCount = footer.FindControl<TextBlock>("CharCount")!;
                var newBtn = VisualExtensions.GetVisualDescendants(footer)
                    .OfType<IconButton>()
                    .First(b => b.Label == "New");

                // Without a provider, Translate button is disabled.
                Assert.False(translateBtn.IsEnabled);
                Assert.True(inputHint.IsVisible);
                Assert.False(secretBanner.IsVisible);

                // Adding a provider enables Translate button.
                settingsService.Mutate(s => s.Providers.Add(new ProviderConfig
                {
                    Name = "p",
                    BaseUrl = "https://example.invalid/v1",
                    Model = "m",
                }));
                main.ViewModel.RefreshProviderLabel();
                Pump(6);
                Assert.True(translateBtn.IsEnabled);

                // Typing into InputBox hides hint, updates CharCount, and triggers secret banner on API key.
                inputBox.Text = "hello sk-1234567890abcdef1234567890abcdef";
                Pump(8);
                Assert.False(inputHint.IsVisible);
                Assert.Contains("41", charCount.Text);
                Assert.True(secretBanner.IsVisible);

                // ClearSecretButton clears source and hides secret banner.
                clearSecretBtn.Command!.Execute(clearSecretBtn.CommandParameter);
                Pump(6);
                Assert.Equal("", inputBox.Text ?? "");
                Assert.False(secretBanner.IsVisible);
                Assert.True(inputHint.IsVisible);

                // New button clears both panes.
                inputBox.Text = "sample";
                main.ViewModel.OutputText = "пример";
                Pump(4);
                newBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(6);
                Assert.Equal("", main.ViewModel.InputText ?? "");
                Assert.Equal("", main.ViewModel.OutputText);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [AvaloniaFact]
    public void MainWindowHistoryFilterSearchClearAndRestoreWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var history = services.GetRequiredService<History>();
            history.Add(new HistoryEntry { Source = "apple", Output = "яблоко", From = "en", To = "ru", Favorite = false });
            history.Add(new HistoryEntry { Source = "banana", Output = "банан", From = "en", To = "ru", Favorite = true });
            history.Add(new HistoryEntry { Source = "cherry", Output = "вишня", From = "en", To = "ru", Favorite = false });

            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.History.Refresh();
            main.Show();
            Pump(10);
            try
            {
                var sidebar = main.FindControl<HistorySidebar>("SidebarView")!;
                var allTab = sidebar.FindControl<ToggleButton>("AllTab")!;
                var favTab = sidebar.FindControl<ToggleButton>("FavTab")!;
                var searchBox = sidebar.FindControl<TextBox>("HistorySearch")!;
                var clearSearchBtn = sidebar.FindControl<IconButton>("ClearHistorySearchButton")!;
                var list = sidebar.FindControl<ListBox>("HistoryList")!;

                Assert.Equal(3, list.ItemCount);
                Assert.True(allTab.IsChecked);

                // Filter to favorites.
                favTab.Command!.Execute(favTab.CommandParameter);
                Pump(6);
                Assert.True(favTab.IsChecked);
                Assert.Equal(1, list.ItemCount);

                // Back to All.
                allTab.Command!.Execute(allTab.CommandParameter);
                Pump(6);
                Assert.Equal(3, list.ItemCount);

                // Search filters list and shows Clear button.
                searchBox.Text = "cherry";
                Pump(6);
                Assert.Equal(1, list.ItemCount);
                Assert.True(clearSearchBtn.IsVisible);

                // Clear search restores all 3 entries.
                clearSearchBtn.Command!.Execute(clearSearchBtn.CommandParameter);
                Pump(6);
                Assert.Equal("", searchBox.Text ?? "");
                Assert.False(clearSearchBtn.IsVisible);
                Assert.Equal(3, list.ItemCount);

                // Selecting an entry restores its source and output into the workspace.
                list.SelectedIndex = 0;
                Pump(6);
                var selected = Assert.IsType<HistoryRow>(list.SelectedItem).Entry;
                Assert.Equal(selected.Source, main.ViewModel.InputText);
                Assert.Equal(selected.Output, main.ViewModel.OutputText);
            }
            finally
            {
                main.Close();
            }
        });
    }

    public class UiDropFileProxy : DispatchProxy
    {
        public string FileName { get; set; } = "";
        public string? LocalPath { get; set; }
        public byte[] Bytes { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Name" => FileName,
            "get_Path" => LocalPath is not null ? new Uri(LocalPath) : new Uri($"file:///virtual/{FileName}"),
            "TryGetLocalPath" => LocalPath,
            "OpenReadAsync" => Task.FromResult<Stream>(new MemoryStream(Bytes, writable: false)),
            "Dispose" => null,
            _ => null,
        };
    }

    static IStorageFile MakeDropFile(string name, string? localPath = null, byte[]? bytes = null)
    {
        var proxy = DispatchProxy.Create<IStorageFile, UiDropFileProxy>();
        var handler = (UiDropFileProxy)(object)proxy;
        handler.FileName = name;
        handler.LocalPath = localPath;
        handler.Bytes = bytes ?? [];
        return proxy;
    }

    static Point CenterInWindow(Visual target, Window window) =>
        target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;

    [AvaloniaFact]
    public async Task MainWindow_DragDropHighlightFilePrecedenceMultiFileAndErrorClear()
    {
        await WithTempHomeAsync(async home =>
        {
            var file1 = Path.Combine(home, "first.txt");
            var file2 = Path.Combine(home, "second.txt");
            await File.WriteAllTextAsync(file1, "dropped file content");
            await File.WriteAllTextAsync(file2, "second file content");

            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var overlay = main.FindControl<Border>("DropHighlightOverlay")!;
                Assert.False(overlay.IsVisible);

                // 1. UX-01: DragOver toggles highlight on; DragLeave hides it.
                var hoverData = new DataTransfer();
                hoverData.Add(DataTransferItem.CreateFile(MakeDropFile("first.txt", localPath: file1)));
                var dragOver = new DragEventArgs(DragDrop.DragOverEvent, hoverData, main, new Point(40, 40), KeyModifiers.None);
                main.RaiseEvent(dragOver);
                Pump(4);
                Assert.True(overlay.IsVisible);
                Assert.Equal(DragDropEffects.Copy, dragOver.DragEffects);

                main.RaiseEvent(new DragEventArgs(DragDrop.DragLeaveEvent, hoverData, main, new Point(40, 40), KeyModifiers.None));
                Pump(4);
                Assert.False(overlay.IsVisible);

                // 2. BUG-11: Drop with both File and Text prefers File over Text, and hides highlight.
                var mixedData = new DataTransfer();
                mixedData.Add(DataTransferItem.CreateText(@"C:\fake\path-should-not-paste.txt"));
                mixedData.Add(DataTransferItem.CreateFile(MakeDropFile("first.txt", localPath: file1)));
                main.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, mixedData, main, new Point(40, 40), KeyModifiers.None));
                Assert.True(overlay.IsVisible);
                main.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, mixedData, main, new Point(40, 40), KeyModifiers.None));
                Pump(8);
                Assert.False(overlay.IsVisible);
                Assert.Equal("dropped file content", main.ViewModel.InputText);

                // 3. BUG-11: Valid drop clears prior IsError, without wiping active busy status when not an error.
                var binaryData = new DataTransfer();
                binaryData.Add(DataTransferItem.CreateFile(MakeDropFile("bad.bin", bytes: [0x41, 0x00, 0x42])));
                main.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, binaryData, main, new Point(40, 40), KeyModifiers.None));
                Pump(8);
                Assert.True(main.ViewModel.IsError);

                var validData = new DataTransfer();
                validData.Add(DataTransferItem.CreateFile(MakeDropFile("first.txt", localPath: file1)));
                main.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, validData, main, new Point(40, 40), KeyModifiers.None));
                Pump(8);
                Assert.False(main.ViewModel.IsError);
                Assert.Equal("dropped file content", main.ViewModel.InputText);

                // Busy non-error status survives valid text drop.
                main.ViewModel.Status = "Translating…";
                main.ViewModel.IsBusy = true;
                var textData = new DataTransfer();
                textData.Add(DataTransferItem.CreateText("dropped while busy"));
                main.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, textData, main, new Point(40, 40), KeyModifiers.None));
                Pump(6);
                Assert.Equal("dropped while busy", main.ViewModel.InputText);
                Assert.Equal("Translating…", main.ViewModel.Status);
                main.ViewModel.IsBusy = false;

                // 4. BUG-11: Multi-file drop loads first file and shows localized multi-file notice.
                var multiData = new DataTransfer();
                multiData.Add(DataTransferItem.CreateFile(MakeDropFile("first.txt", localPath: file1)));
                multiData.Add(DataTransferItem.CreateFile(MakeDropFile("second.txt", localPath: file2)));
                main.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, multiData, main, new Point(40, 40), KeyModifiers.None));
                Pump(8);
                Assert.Equal("dropped file content", main.ViewModel.InputText);
                Assert.Equal(Loc.T("Main_DropMultiFileNotice", "first.txt", 1), main.ViewModel.Status);
                Assert.False(main.ViewModel.IsError);
            }
            finally
            {
                main.ForceClose();
            }
        });
    }

    [AvaloniaFact]
    public async Task MainWindow_DropDirectlyOnInputBoxOutputBoxAndWhileRecordingWorks()
    {
        await WithTempHomeAsync(async home =>
        {
            var ct = TestContext.Current.CancellationToken;
            var file = Path.Combine(home, "direct.txt");
            await File.WriteAllTextAsync(file, "dropped directly on textbox", ct);

            var collection = new ServiceCollection();
            collection.AddHakata();
            collection.AddSingleton<IAudioRecorder>(new TrackingUiRecorder()); // CI has no microphone
            using var services = collection.BuildServiceProvider();
            var settingsSvc = services.GetRequiredService<SettingsService>();
            settingsSvc.Mutate(s =>
            {
                s.OnboardingCompleted = true;
                s.Providers.Add(new ProviderConfig { Name = "p", BaseUrl = "https://example.invalid/v1", Model = "m1" });
            });
            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.RefreshProviderLabel();
            main.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var workspace = main.FindControl<TranslationWorkspace>("WorkspaceView")!;
                var inputBox = workspace.FindControl<TextBox>("InputBox")!;
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;

                // Drop onto InputBox directly
                var data1 = new DataTransfer();
                data1.Add(DataTransferItem.CreateFile(MakeDropFile("direct.txt", localPath: file)));
                inputBox.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, data1, inputBox, new Point(10, 10), KeyModifiers.None));
                Dispatcher.UIThread.RunJobs();
                inputBox.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data1, inputBox, new Point(10, 10), KeyModifiers.None));
                for (var i = 0; i < 10; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10, ct);
                }
                Assert.Equal("dropped directly on textbox", main.ViewModel.InputText);

                // Drop onto OutputBox directly
                main.ViewModel.InputText = "before output drop";
                var data2 = new DataTransfer();
                data2.Add(DataTransferItem.CreateFile(MakeDropFile("direct.txt", localPath: file)));
                outputBox.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data2, outputBox, new Point(10, 10), KeyModifiers.None));
                for (var i = 0; i < 10; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10, ct);
                }
                Assert.Equal("dropped directly on textbox", main.ViewModel.InputText);

                // Drop while Dictation.IsRecording preserves active recording status
                main.ViewModel.Dictation.ToggleMicCommand.Execute(null);
                Assert.True(main.ViewModel.Dictation.IsRecording);
                var recStatus = main.ViewModel.Status;
                main.ViewModel.InputText = "before rec drop";
                var data3 = new DataTransfer();
                data3.Add(DataTransferItem.CreateText("dropped during recording"));
                main.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data3, main, new Point(10, 10), KeyModifiers.None));
                for (var i = 0; i < 6; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10, ct);
                }
                Assert.Equal("dropped during recording", main.ViewModel.InputText);
                Assert.Equal(recStatus, main.ViewModel.Status);
                main.ViewModel.Dictation.DiscardRecording();
            }
            finally
            {
                main.ForceClose();
            }
        });
    }

    sealed class UiBlockingProvider : ITranslationProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to, TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("en");
        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", new List<Alternative>()));
        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(new List<WordInsight>());
        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(existing);
        public Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("");
        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(source);
    }

    [AvaloniaFact]
    public async Task MainWindow_KeyboardPopupsContextFlyoutEscDisarmAndModelessPopover()
    {
        await WithTempHomeAsync(async _ =>
        {
            var blocking = new UiBlockingProvider();
            var collection = new ServiceCollection();
            collection.AddHakata();
            collection.AddSingleton<ITranslationProvider>(blocking);
            using var services = collection.BuildServiceProvider();

            var settingsSvc = services.GetRequiredService<SettingsService>();
            settingsSvc.Mutate(s =>
            {
                s.OnboardingCompleted = true;
                s.SourceLang = "en";
                s.TargetLang = "de";
                s.Providers.Add(new ProviderConfig { Name = "p", BaseUrl = "https://example.invalid/v1", Model = "m1" });
                s.Options.Presets.Add(new TranslationPreset { Id = "p1", Name = "Formal", Formality = Formality.Formal });
            });
            var history = services.GetRequiredService<History>();
            history.Add(new HistoryEntry { From = "en", To = "de", Source = "one", Output = "eins" });

            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.History.Refresh();
            main.ViewModel.Presets.Reload();
            main.ViewModel.RefreshProviderLabel();
            main.Show();
            Pump(10);
            try
            {
                var sidebar = main.FindControl<HistorySidebar>("SidebarView")!;
                var clearBtn = sidebar.FindControl<IconButton>("ClearHistoryButton")!;
                var optionsBar = main.FindControl<TranslationOptionsBar>("OptionsBarView")!;
                var deletePresetBtn = optionsBar.FindControl<IconButton>("DeletePresetButton")!;
                var workspace = main.FindControl<TranslationWorkspace>("WorkspaceView")!;
                var inputBox = workspace.FindControl<TextBox>("InputBox")!;
                var header = main.FindControl<MainHeader>("HeaderView")!;
                var modelButton = header.FindControl<Button>("ModelButton")!;

                // Start an active translation so Esc cancellation would be observable via IsBusy.
                main.ViewModel.InputText = "hello";
                var translateTask = main.ViewModel.TranslateAsync();
                await blocking.Started.Task;
                Pump(4);
                Assert.True(main.ViewModel.IsBusy);

                // 1. Arm ClearHistoryButton and focus it -> Esc disarms without cancelling translation.
                clearBtn.Focus();
                clearBtn.Command!.Execute(clearBtn.CommandParameter);
                Pump(4);
                Assert.True(main.ViewModel.History.ClearArmed);
                main.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Pump(4);
                Assert.False(main.ViewModel.History.ClearArmed);
                Assert.True(main.ViewModel.IsBusy);

                // 2. Arm Presets.DeleteArmed inside OptionsBarView -> Esc disarms without cancelling translation.
                main.ViewModel.Chrome.OptionsVisible = true;
                main.ViewModel.Presets.SelectedPreset = main.ViewModel.Presets.Items[0];
                Pump(4);
                deletePresetBtn.Focus();
                deletePresetBtn.Command!.Execute(deletePresetBtn.CommandParameter);
                Pump(4);
                Assert.True(main.ViewModel.Presets.DeleteArmed);
                main.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Pump(4);
                Assert.False(main.ViewModel.Presets.DeleteArmed);
                Assert.True(main.ViewModel.IsBusy);

                // 3. Open InputBox.ContextFlyout -> Esc must not cancel active translation.
                Assert.NotNull(inputBox.ContextFlyout);
                inputBox.ContextFlyout!.ShowAt(inputBox);
                Pump(4);
                Assert.True(inputBox.ContextFlyout.IsOpen);
                main.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Pump(4);
                Assert.True(main.ViewModel.IsBusy);
                inputBox.ContextFlyout.Hide();
                Pump(4);

                // 4. Open light-dismiss ModelButton.Flyout -> Ctrl+B must NOT toggle sidebar.
                var modelFlyout = Assert.IsType<Flyout>(modelButton.Flyout);
                var sidebarBefore = main.ViewModel.Chrome.SidebarVisible;
                modelFlyout.ShowAt(modelButton);
                Pump(4);
                Assert.True(modelFlyout.IsOpen);
                main.KeyPressQwerty(PhysicalKey.B, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
                Pump(4);
                Assert.Equal(sidebarBefore, main.ViewModel.Chrome.SidebarVisible);
                modelFlyout.Hide();
                Pump(4);

                // Cancel active translation cleanly first (verifying plain Esc cancels when nothing else intercepts).
                inputBox.Focus();
                main.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Pump(4);
                await WithTimeout(translateTask, "cancel active translation");
                Assert.False(main.ViewModel.IsBusy);

                // 5. Park modeless WordInsightPopup open -> Ctrl+B still toggles sidebar, while Esc closes popover first
                //    without cancelling active Speak playback.
                var insightPopup = workspace.FindControl<InsightCard>("InsightCard")!.FindControl<Popup>("WordInsightPopup")!;
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                Assert.False(insightPopup.IsLightDismissEnabled);
                main.ViewModel.OutputText = "hallo";
                main.ViewModel.IsStale = false;
                main.ViewModel.Insights = [new WordInsight { Word = "hello", Current = "hallo" }];
                outputBox.Focus();
                outputBox.SelectionStart = 0;
                outputBox.SelectionEnd = 5;
                Pump(4);
                Assert.True(await workspace.TriggerInsightsShortcutAsync());
                Pump(4);
                Assert.True(insightPopup.IsOpen);

                main.ViewModel.Speak.IsSpeaking = true;
                main.KeyPressQwerty(PhysicalKey.B, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
                Pump(4);
                Assert.NotEqual(sidebarBefore, main.ViewModel.Chrome.SidebarVisible);

                main.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Pump(4);
                Assert.False(insightPopup.IsOpen);
                Assert.True(main.ViewModel.Speak.IsSpeaking);

                // 6. While the user chooses one of identical words -> Esc cancels only the choice.
                main.ViewModel.OutputText = "hallo, hallo";
                main.ViewModel.IsStale = false;
                main.ViewModel.ApplyInsightVariant(main.ViewModel.Insights[0], "servus", 0, 0);
                Assert.NotNull(main.ViewModel.InsightPick);
                Pump(4);
                main.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Pump(4);
                Assert.Null(main.ViewModel.InsightPick);
                Assert.True(main.ViewModel.Speak.IsSpeaking);

                // 7. So does a click outside the workspace.
                main.ViewModel.ApplyInsightVariant(main.ViewModel.Insights[0], "servus", 0, 0);
                Assert.NotNull(main.ViewModel.InsightPick);
                Pump(4);
                var footer = main.FindControl<MainFooter>("FooterView")!;
                main.MouseDown(footer.TranslatePoint(new Point(3, 3), main)!.Value, MouseButton.Left);
                Pump(4);
                Assert.Null(main.ViewModel.InsightPick);
                Assert.Equal("hallo, hallo", main.ViewModel.OutputText);

                // 8. Ctrl+Z undoes a replacement wherever the focus is, except in another text box.
                // the headless platform need not use the keys of the OS it runs on: press what the text box listens for
                var undo = main.GetPlatformSettings()!.HotkeyConfiguration.Undo[0];
                var modifier = (RawInputModifiers)undo.KeyModifiers;
                main.ViewModel.OutputText = "sag hallo";
                main.ViewModel.IsStale = false;
                Assert.True(main.ViewModel.ApplyInsightVariant(main.ViewModel.Insights[0], "servus", 0, 0) >= 0);
                Assert.Equal("sag servus", main.ViewModel.OutputText);
                inputBox.Focus();
                main.KeyPressQwerty(PhysicalKey.Z, modifier);
                Pump(4);
                Assert.Equal("sag servus", main.ViewModel.OutputText);
                modelButton.Focus();
                main.KeyPressQwerty(PhysicalKey.Z, modifier);
                Pump(4);
                Assert.Equal("sag hallo", main.ViewModel.OutputText);
                Assert.False(main.ViewModel.Insights[0].CanRevertWord);

                Assert.True(main.ViewModel.ApplyInsightVariant(main.ViewModel.Insights[0], "servus", 0, 0) >= 0);
                workspace.InspectInsightInPopover(main.ViewModel.Insights[0]);
                Pump(4);
                Assert.True(insightPopup.IsOpen);
                var popoverRoot = workspace.FindControl<InsightCard>("InsightCard")!.FindControl<StackPanel>("WordInsightPopoverRoot")!;
                Assert.True(popoverRoot.IsKeyboardFocusWithin);
                popoverRoot.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Z,
                    KeyModifiers = undo.KeyModifiers,
                    Source = popoverRoot,
                });
                Pump(4);
                Assert.Equal("sag hallo", main.ViewModel.OutputText);
                main.ViewModel.Speak.IsSpeaking = false;
            }
            finally
            {
                main.ForceClose();
            }
        });
    }

    [AvaloniaFact]
    public void MainWindow_HistoryRightClickSelectsWithoutRestoreAndLeftReclickRestores()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var history = services.GetRequiredService<History>();
            var e1 = new HistoryEntry { From = "en", To = "de", Source = "first source", Output = "erste ausgabe" };
            var e2 = new HistoryEntry { From = "en", To = "fr", Source = "second source", Output = "deuxieme sortie" };
            history.Add(e1);
            history.Add(e2);

            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.History.Refresh();
            main.Show();
            Pump(10);
            try
            {
                var sidebar = main.FindControl<HistorySidebar>("SidebarView")!;
                var list = sidebar.FindControl<ListBox>("HistoryList")!;

                // Select e1 first, then write unsaved workspace edits.
                var row1 = main.ViewModel.History.Rows.First(r => ReferenceEquals(r.Entry, e1));
                list.SelectedItem = row1;
                Pump(6);
                main.ViewModel.InputText = "unsaved workspace input";
                main.ViewModel.OutputText = "unsaved workspace output";
                Pump(4);

                var item2 = VisualExtensions.GetVisualDescendants(list)
                    .OfType<ListBoxItem>()
                    .First(i => i.DataContext is HistoryRow r && ReferenceEquals(r.Entry, e2));
                var pt2 = CenterInWindow(item2, main);

                // Right-click unselected e2: selects e2 for context actions without overwriting workspace.
                main.MouseDown(pt2, MouseButton.Right, RawInputModifiers.None);
                Pump(4);
                main.MouseUp(pt2, MouseButton.Right, RawInputModifiers.None);
                Pump(6);

                Assert.Same(e2, main.ViewModel.History.SelectedEntry);
                Assert.Equal("unsaved workspace input", main.ViewModel.InputText);
                Assert.Equal("unsaved workspace output", main.ViewModel.OutputText);

                // Close any opened context menu before left-clicking e2.
                sidebar.CloseContextMenu();
                Pump(4);

                // Left-click already-selected e2: re-restores e2 into workspace.
                main.MouseDown(pt2, MouseButton.Left, RawInputModifiers.None);
                Pump(2);
                main.MouseUp(pt2, MouseButton.Left, RawInputModifiers.None);
                Pump(6);

                Assert.Equal(e2.Source, main.ViewModel.InputText);
                Assert.Equal(e2.Output, main.ViewModel.OutputText);
            }
            finally
            {
                main.ForceClose();
            }
        });
    }

    [AvaloniaFact]
    public void MainWindow_ShortcutsFlyoutContainsCtrlIAndOpenSettingsClosesTransientPopups()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var header = main.FindControl<MainHeader>("HeaderView")!;
                var shortcutsBtn = header.FindControl<IconButton>("ShortcutsButton")!;
                var shortcutsFlyout = Assert.IsType<Flyout>(shortcutsBtn.Flyout);
                var flyoutContent = Assert.IsAssignableFrom<Control>(shortcutsFlyout.Content);

                // UX-04: Shortcuts flyout includes Ctrl+I and localized Main_ShortcutInsights.
                var shortcutLabel = Loc.T("Main_ShortcutInsights");
                Assert.False(string.IsNullOrWhiteSpace(shortcutLabel));
                var texts = VisualExtensions.GetVisualDescendants(flyoutContent)
                    .OfType<TextBlock>()
                    .Select(tb => tb.Text)
                    .ToList();
                Assert.Contains(ShortcutPlatform.FormatShortcut("Ctrl+I"), texts);
                Assert.Contains(shortcutLabel, texts);

                // UX-05: Opening Settings (from tray/menu/command) closes open flyouts immediately.
                shortcutsFlyout.ShowAt(shortcutsBtn);
                Pump(4);
                Assert.True(shortcutsFlyout.IsOpen);

                main.OpenSettingsFromTray();
                Pump(10);

                Assert.False(shortcutsFlyout.IsOpen);
                Assert.True(main.IsSettingsOpen);

                // Close SettingsWindow, open modeless WordInsightPopup, and verify Ctrl+, closes it too.
                foreach (var owned in main.OwnedWindows.ToList())
                    owned.Close();
                Pump(6);
                var workspace = main.FindControl<TranslationWorkspace>("WorkspaceView")!;
                var outputBox = workspace.FindControl<TextBox>("OutputBox")!;
                var insightPopup = workspace.FindControl<InsightCard>("InsightCard")!.FindControl<Popup>("WordInsightPopup")!;
                main.ViewModel.OutputText = "hallo";
                main.ViewModel.Insights = [new WordInsight { Word = "hello", Current = "hallo" }];
                outputBox.Focus();
                outputBox.SelectionStart = 0;
                outputBox.SelectionEnd = 5;
                Pump(4);
                Assert.True(workspace.TriggerInsightsShortcutAsync().GetAwaiter().GetResult());
                Pump(4);
                Assert.True(insightPopup.IsOpen);

                main.KeyPressQwerty(PhysicalKey.Comma, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
                Pump(10);

                Assert.False(insightPopup.IsOpen);
                Assert.True(main.IsSettingsOpen);
            }
            finally
            {
                foreach (var owned in main.OwnedWindows.ToList())
                    owned.Close();
                main.ForceClose();
            }
        });
    }

    sealed class ControllableTranslationProvider : ITranslationProvider
    {
        public TaskCompletionSource Started { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset()
        {
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to, TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            yield return "hallo";
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("en");
        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", new List<Alternative>()));
        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(new List<WordInsight>());
        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(existing);
        public Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("");
        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(source);
    }

    sealed class ControllableUiSpeechProvider : ISpeechProvider
    {
        public TaskCompletionSource SpeakStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SpeakRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SpeakCalls { get; private set; }

        public void ResetSpeak()
        {
            SpeakStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SpeakRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("dictated");

        public async Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct)
        {
            SpeakCalls++;
            SpeakStarted.TrySetResult();
            await SpeakRelease.Task.WaitAsync(ct);
            return ([1, 2, 3], "audio/mpeg", 0d);
        }
    }

    sealed class TrackingUiRecorder : IAudioRecorder
    {
        public bool IsRecording { get; private set; }
        public int StopCalls { get; private set; }
        public void Start() => IsRecording = true;
        public byte[] Stop()
        {
            StopCalls++;
            IsRecording = false;
            return Wav.FromPcm(new byte[3200], MicrophoneRecorder.SampleRate, 1, 16);
        }
        public void Dispose() => IsRecording = false;
    }

    [AvaloniaFact]
    public async Task MainWindow_HideToTrayAndClosedStopSpeechAndDictationWithoutCancellingTranslation()
    {
        await WithTempHomeAsync(async _ =>
        {
            var translation = new ControllableTranslationProvider();
            var speech = new ControllableUiSpeechProvider();
            var recorder = new TrackingUiRecorder();
            var player = new FakePlayer();

            var collection = new ServiceCollection();
            collection.AddHakata();
            collection.AddSingleton<ITranslationProvider>(translation);
            collection.AddSingleton<ISpeechProvider>(speech);
            collection.AddSingleton<IAudioRecorder>(recorder);
            collection.AddSingleton<ISpeechPlayer>(player);
            using var services = collection.BuildServiceProvider();

            var settingsSvc = services.GetRequiredService<SettingsService>();
            settingsSvc.Mutate(s =>
            {
                s.OnboardingCompleted = true;
                s.SourceLang = "en";
                s.TargetLang = "de";
                s.Providers.Add(new ProviderConfig { Name = "Cloud", BaseUrl = "https://api.example.com/v1", Model = "m1" });
            });

            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.RefreshProviderLabel();
            main.Show();
            Pump(10);
            try
            {
                main.ViewModel.InputText = "hello";
                var translateTask = main.ViewModel.TranslateAsync();
                await WithTimeout(translation.Started.Task, "main translate started");
                Assert.True(main.ViewModel.IsBusy);

                main.ViewModel.OutputText = "hallo";
                var speakTask = main.ViewModel.Speak.ToggleCommand.ExecuteAsync(null);
                await WithTimeout(speech.SpeakStarted.Task, "main speak started");
                await main.ViewModel.Dictation.ToggleMicCommand.ExecuteAsync(null);
                Assert.True(main.ViewModel.Speak.IsSpeaking);
                Assert.True(main.ViewModel.Dictation.IsRecording);

                var statusBeforeHide = main.ViewModel.Status;
                main.HideToTray();
                Pump(8);
                await WithTimeout(speakTask, "hide to tray stops speak");

                Assert.False(main.IsVisible);
                Assert.False(main.ViewModel.Dictation.IsRecording);
                Assert.False(main.ViewModel.Speak.IsSpeaking);
                Assert.True(main.ViewModel.IsBusy);
                Assert.NotEqual(Loc.T("VM_Dictation_RecordingDiscarded"), main.ViewModel.Status);
                Assert.NotEqual(Loc.T("VM_Speak_PlaybackStopped"), main.ViewModel.Status);
                Assert.Equal(statusBeforeHide, main.ViewModel.Status);

                translation.Release.TrySetResult();
                await WithTimeout(translateTask, "translation finishes after HideToTray");
                Assert.False(main.ViewModel.IsBusy);

                main.ShowFromTray();
                Pump(6);
                speech.ResetSpeak();
                main.ViewModel.OutputText = "nochmal";
                var speakTask2 = main.ViewModel.Speak.ToggleCommand.ExecuteAsync(null);
                await WithTimeout(speech.SpeakStarted.Task, "second speak started");
                await main.ViewModel.Dictation.ToggleMicCommand.ExecuteAsync(null);
                Assert.True(main.ViewModel.Speak.IsSpeaking);
                Assert.True(main.ViewModel.Dictation.IsRecording);

                main.ForceClose();
                Pump(8);
                await WithTimeout(speakTask2, "closed stops speak");
                Assert.False(main.ViewModel.Dictation.IsRecording);
                Assert.False(main.ViewModel.Speak.IsSpeaking);
                Assert.False(main.ViewModel.IsBusy);
            }
            finally
            {
                translation.Release.TrySetResult();
                speech.SpeakRelease.TrySetResult();
                main.ForceClose();
            }
        });
    }

    [AvaloniaFact]
    public async Task TranslationWorkspace_ActiveClassesCtrlClickGuardAndCanSpeakCanExportSoundStates()
    {
        await WithTempHomeAsync(async _ =>
        {
            var speech = new ControllableUiSpeechProvider();
            var recorder = new TrackingUiRecorder();
            var player = new FakePlayer();

            var collection = new ServiceCollection();
            collection.AddHakata();
            collection.AddSingleton<ISpeechProvider>(speech);
            collection.AddSingleton<IAudioRecorder>(recorder);
            collection.AddSingleton<ISpeechPlayer>(player);
            using var services = collection.BuildServiceProvider();

            var settingsSvc = services.GetRequiredService<SettingsService>();
            settingsSvc.Mutate(s =>
            {
                s.OnboardingCompleted = true;
                s.CacheSound = false;
                s.Providers.Add(new ProviderConfig { Name = "Incomplete", BaseUrl = "", Model = "" });
            });

            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.RefreshProviderLabel();
            main.Show();
            Pump(10);
            try
            {
                var workspace = main.FindControl<TranslationWorkspace>("WorkspaceView")!;
                var micBtn = workspace.FindControl<IconButton>("MicButton")!;
                var speakBtn = workspace.FindControl<IconButton>("SpeakButton")!;
                var exportBtn = workspace.FindControl<IconButton>("ExportSoundButton")!;

                // 1. Without a valid Sound route, CanSpeak and CanExportSound remain false even with OutputText.
                main.ViewModel.OutputText = "hallo";
                Pump(4);
                Assert.False(main.ViewModel.CanSpeak);
                Assert.False(main.ViewModel.CanExportSound);
                Assert.False(speakBtn.IsEnabled);
                Assert.False(exportBtn.IsEnabled);

                // Ctrl+clicking disabled SpeakButton must NOT trigger ForceToggleCommand.
                var pointer = new Avalonia.Input.Pointer(0, PointerType.Mouse, true);
                var ctrlLeftProps = new PointerPointProperties(
                    RawInputModifiers.LeftMouseButton | RawInputModifiers.Control,
                    PointerUpdateKind.LeftButtonPressed);
                speakBtn.RaiseEvent(new PointerPressedEventArgs(
                    speakBtn, pointer, speakBtn, new Point(4, 4), 0, ctrlLeftProps, ShortcutPlatform.PrimaryModifier));
                Pump(4);
                Assert.Equal(0, speech.SpeakCalls);

                // 2. Adding a valid provider and calling RefreshProviderLabel enables CanSpeak and CanExportSound.
                settingsSvc.Mutate(s => s.Providers[0].BaseUrl = "https://api.example.com/v1");
                main.ViewModel.RefreshProviderLabel();
                Pump(6);
                Assert.True(main.ViewModel.CanSpeak);
                Assert.True(main.ViewModel.CanExportSound);
                Assert.True(speakBtn.IsEnabled);

                // 3. MicButton gets "active" class while Dictation.IsRecording.
                await main.ViewModel.Dictation.ToggleMicCommand.ExecuteAsync(null);
                Pump(4);
                Assert.Contains("active", micBtn.Classes);
                main.ViewModel.Dictation.DiscardRecording(silent: true);
                Pump(4);
                Assert.DoesNotContain("active", micBtn.Classes);

                // 4. Ctrl+clicking enabled SpeakButton triggers ForceToggleCommand; SpeakButton gets "active" class;
                //    CanExportSound is false during IsFetching/IsSpeaking while CanSpeak remains true to allow Stop.
                speakBtn.RaiseEvent(new PointerPressedEventArgs(
                    speakBtn, pointer, speakBtn, new Point(4, 4), 0, ctrlLeftProps, ShortcutPlatform.PrimaryModifier));
                await WithTimeout(speech.SpeakStarted.Task, "workspace ctrl-click speak started");
                Pump(4);
                Assert.Equal(1, speech.SpeakCalls);
                Assert.True(main.ViewModel.Speak.IsFetching);
                Assert.True(main.ViewModel.Speak.IsSpeaking);
                Assert.Contains("active", speakBtn.Classes);
                Assert.True(main.ViewModel.CanSpeak);
                Assert.False(main.ViewModel.CanExportSound);

                speech.SpeakRelease.TrySetResult();
                await WithTimeout(main.ViewModel.WhenIdleAsync(), "workspace speak idle");
                Pump(4);
                Assert.DoesNotContain("active", speakBtn.Classes);
                Assert.True(main.ViewModel.CanExportSound);

                // 5. While ClipForExportAsync is exporting, CanSpeak and CanExportSound both disable.
                speech.ResetSpeak();
                var exportTask = main.ViewModel.Speak.ClipForExportAsync();
                await WithTimeout(speech.SpeakStarted.Task, "workspace export started");
                Pump(4);
                Assert.True(main.ViewModel.Speak.IsExporting);
                Assert.False(main.ViewModel.CanSpeak);
                Assert.False(main.ViewModel.CanExportSound);

                speech.SpeakRelease.TrySetResult();
                await WithTimeout(exportTask, "workspace export finished");
                Pump(4);
                Assert.True(main.ViewModel.CanSpeak);
                Assert.True(main.ViewModel.CanExportSound);
            }
            finally
            {
                speech.SpeakRelease.TrySetResult();
                main.ForceClose();
            }
        });
    }
}
