using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Settings;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata;

public partial class UiTests
{
    [AvaloniaFact]
    public void SettingsWindowSearchFiltersAndJumpsToTab()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var searchBox = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBox>()
                    .First(t => t.Name == "PART_SearchBox");
                var resultsList = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<ListBox>()
                    .First(l => l.Name == "PART_SearchResults");

                Assert.Equal(0, tabs.SelectedIndex);
                Assert.False(resultsList.IsVisible);

                searchBox.Text = "glossary";
                Pump(8);
                Assert.True(resultsList.IsVisible);
                Assert.True(resultsList.ItemCount > 0);

                var glossaryEntry = resultsList.Items.Cast<SettingsSearchEntry>()
                    .First(e => e.Title.Contains("Glossary", System.StringComparison.OrdinalIgnoreCase)
                             || e.ContextLine.Contains("Glossary", System.StringComparison.OrdinalIgnoreCase));
                var item = Assert.IsType<ListBoxItem>(resultsList.ContainerFromItem(glossaryEntry));
                item.RaiseEvent(new Avalonia.Input.TappedEventArgs(
                    Avalonia.Input.InputElement.TappedEvent,
                    new Avalonia.Input.PointerEventArgs(
                        Avalonia.Input.InputElement.PointerReleasedEvent,
                        item,
                        new Avalonia.Input.Pointer(0, Avalonia.Input.PointerType.Mouse, true),
                        item,
                        new Avalonia.Point(1, 1),
                        0,
                        new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PointerUpdateKind.LeftButtonReleased),
                        Avalonia.Input.KeyModifiers.None)));
                Pump(8);
                var glossaryTab = window.FindControl<Control>("GlossaryTab");
                Assert.Same(glossaryTab, tabs.SelectedItem);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [AvaloniaFact]
    public void SettingsWindowSaveValidatesAndPersistsProvider()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                var errorText = window.FindControl<TextBlock>("ErrorText")!;
                var saveBtn = VisualExtensions.GetVisualDescendants(window)
                    .OfType<Button>()
                    .First(b => b.Classes.Contains("dialogPrimary"));

                if (vm.Providers.Rows.Count == 0)
                    vm.Providers.AddProviderCommand.Execute(null);
                var row = vm.Providers.Rows[0];
                row.Name = "MyProvider";
                row.BaseUrl = "not-a-valid-url";
                row.Model = "m1";
                Pump(6);

                saveBtn.Command!.Execute(saveBtn.CommandParameter);
                Pump(6);
                Assert.True(vm.IsError);
                Assert.True(window.IsVisible);
                Assert.False(string.IsNullOrWhiteSpace(errorText.Text));

                row.BaseUrl = "https://example.invalid/v1";
                Pump(6);
                saveBtn.Command.Execute(saveBtn.CommandParameter);
                Pump(8);
                Assert.False(window.IsVisible);
                Assert.Contains(settingsService.Settings.Providers, p => p.Name == "MyProvider" && p.BaseUrl == "https://example.invalid/v1");
                Assert.Contains(SettingsService.Load().Providers, p => p.Name == "MyProvider");
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    [AvaloniaFact]
    public void SettingsWindowCancelDiscardsUnsavedChanges()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            var originalMinimize = settingsService.Settings.MinimizeToTray;

            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                var cancelBtn = VisualExtensions.GetVisualDescendants(window)
                    .OfType<Button>()
                    .First(b => b.Classes.Contains("dialogAction"));

                vm.MinimizeToTray = !originalMinimize;
                Pump(4);
                Assert.True(vm.IsDirty);

                cancelBtn.Command!.Execute(cancelBtn.CommandParameter);
                Pump(8);
                Assert.Equal(originalMinimize, settingsService.Settings.MinimizeToTray);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    [AvaloniaFact]
    public void SettingsWindowProfilesTabCreateSelectAndCloneFlow()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Settings.Providers.Add(new ProviderConfig
            {
                Name = "OpenAI",
                BaseUrl = "https://api.example.com/v1",
                Model = "gpt-4o",
            });

            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var profilesTab = window.FindControl<Control>("ProfilesTab")!;
                tabs.SelectedItem = profilesTab;
                Pump(10);

                var profiles = vm.Profiles;
                profiles.NewName = "Work";
                Assert.True(profiles.CanCreateNew);
                profiles.CreateCommand.Execute(null);
                Pump(8);

                Assert.Equal(2, profiles.Rows.Count);
                Assert.Equal("Work", profiles.Selected?.Name);
                Assert.True(profiles.HasStatus);
                Assert.False(profiles.StatusIsError);
                Assert.True(profiles.CanSwitchSelected);
                Assert.True(profiles.CanModifySelected);
                Assert.True(profiles.CanDeleteSelected);

                profiles.StartCloneCommand.Execute(null);
                Pump(4);
                Assert.True(profiles.IsCloning);
                Assert.True(profiles.CanConfirmClone);
                profiles.CancelCloneCommand.Execute(null);
                Pump(4);
                Assert.False(profiles.IsCloning);

                // Verify settings search indexes the redesigned ProfilesPage controls under Manage profiles
                var index = SettingsSearchIndex.Build(tabs);
                var deleteMatches = SettingsSearchIndex.Search(index, "Delete profile");
                Assert.Contains(deleteMatches, e => ReferenceEquals(e.Tab, profilesTab));
                var folderMatches = SettingsSearchIndex.Search(index, "Open profile folder");
                Assert.Contains(folderMatches, e => ReferenceEquals(e.Tab, profilesTab));
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    [AvaloniaFact]
    public void HotkeyRecordingCancelButtonDoesNotRestartAndCapturesEscapeAndCtrlF()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settings = services.GetRequiredService<SettingsService>().Settings;
            settings.GlobalHotkeyEnabled = true;
            settings.GlobalHotkey = "Ctrl+Alt+T";

            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var quickTab = window.FindControl<Control>("QuickTranslateTab")!;
                tabs.SelectedItem = quickTab;
                Pump(10);

                var page = window.FindControl<Hakata.Views.Settings.QuickTranslatePage>("QuickTranslatePageView")!;
                var box = page.FindControl<TextBox>("GlobalHotkeyBox")!;
                var button = page.FindControl<IconButton>("RecordHotkeyButton")!;

                // 1. Clicking Cancel on RecordHotkeyButton (even while keyboard-focusable) must not trigger LostFocus -> immediate restart.
                Assert.True(button.Focusable);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(4);
                Assert.True(page.IsRecordingHotkey);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(4);
                Assert.False(page.IsRecordingHotkey);
                Assert.Equal(GlobalHotkeyParser.FormatDisplay("Ctrl+Alt+T"), box.Text);

                // 2. Pressing Escape while recording cancels recording without closing SettingsWindow.
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(4);
                Assert.True(page.IsRecordingHotkey);
                box.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Source = box,
                });
                Pump(4);
                Assert.False(page.IsRecordingHotkey);
                Assert.True(window.IsVisible);
                Assert.Equal(GlobalHotkeyParser.FormatDisplay("Ctrl+Alt+T"), box.Text);

                // 3. Pressing Ctrl+Shift+F while recording binds the hotkey instead of focusing Settings search.
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(4);
                Assert.True(page.IsRecordingHotkey);
                box.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.F,
                    KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
                    Source = box,
                });
                Pump(4);
                Assert.False(page.IsRecordingHotkey);
                Assert.Equal("Ctrl+Shift+F", box.Text);

                // 4. The context hotkey has its own recorder. Starting it while the other one records cancels the other.
                var vm = Assert.IsType<SettingsViewModel>(page.DataContext);
                var contextBox = page.FindControl<TextBox>("ContextHotkeyBox")!;
                var contextButton = page.FindControl<IconButton>("RecordContextHotkeyButton")!;
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(4);
                contextButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(4);
                Assert.True(page.IsRecordingHotkey);
                Assert.Equal(("Ctrl+Shift+F", ""), (box.Text, contextBox.Text));
                contextBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.J,
                    KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt,
                    Source = contextBox,
                });
                Pump(4);
                Assert.False(page.IsRecordingHotkey);
                Assert.True(contextBox.IsReadOnly);
                Assert.Equal(("Ctrl+Shift+F", "Ctrl+Alt+J"), (vm.GlobalHotkey, vm.ContextHotkey));
                Assert.True(vm.IsDirty);

                vm.ClearContextHotkeyCommand.Execute(null);
                Pump(2);
                Assert.Equal("", contextBox.Text);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    [AvaloniaFact]
    public void EmptyModelPickerDownArrowAndProfilesBlankDoubleTapGuards()
    {
        // 1. PickerUi.EnableOnDemand must not mark Key.Down handled when an empty ModelPicker stays closed.
        var picker = new ModelPicker { ItemsSource = System.Array.Empty<string>() };
        var host = new Window { Width = 400, Height = 200, Content = picker };
        PickerUi.EnableOnDemand(host);
        host.Show();
        Pump(8);
        try
        {
            var inputBox = VisualExtensions.GetVisualDescendants(picker).OfType<TextBox>().First();
            var down = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Down,
                Source = inputBox,
            };
            inputBox.RaiseEvent(down);
            Pump(4);
            Assert.False(picker.IsDropDownOpen);
        }
        finally
        {
            host.Close();
        }

        // 2. ProfilesPage double-tapping empty ListBox space (not a ListBoxItem) must not switch profiles.
        WithTempHome(_ =>
        {
            var switchedTo = new System.Collections.Generic.List<string>();
            var switcher = new RecordingProfileSwitcher(id => switchedTo.Add(id));
            var vm = new ProfilesViewModel(switcher);
            vm.NewName = "Work";
            vm.CreateCommand.Execute(null);
            var workRow = vm.Rows.First(p => p.Name == "Work");
            vm.SetSelection([workRow]);
            Assert.True(vm.SwitchToCommand.CanExecute(workRow));

            var page = new Hakata.Views.Settings.ProfilesPage { DataContext = vm };
            var win = new Window { Width = 600, Height = 500, Content = page };
            win.Show();
            Pump(8);
            try
            {
                var list = VisualExtensions.GetVisualDescendants(page).OfType<ListBox>().First();
                var tap = new TappedEventArgs(InputElement.DoubleTappedEvent, null!) { Source = list };
                list.RaiseEvent(tap);
                Pump(4);
                Assert.Empty(switchedTo);
            }
            finally
            {
                win.Close();
            }
        });
    }

    [AvaloniaFact]
    public void QuickTranslateModelControlsAlignInStandardSettingsRows()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settings = services.GetRequiredService<SettingsService>().Settings;
            settings.Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-mini" },
                new ProviderConfig { Name = "OpenRouter", BaseUrl = "https://openrouter.ai/api/v1", Model = "openai/gpt-5-mini" },
            ];

            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var quickTab = window.FindControl<Control>("QuickTranslateTab")!;
                tabs.SelectedItem = quickTab;
                Pump(10);

                var page = window.FindControl<Hakata.Views.Settings.QuickTranslatePage>("QuickTranslatePageView")!;
                Assert.Empty(VisualExtensions.GetVisualDescendants(page).OfType<TierRoutingRow>());

                var tier = page.FindControl<SearchablePicker>("QuickTierBox")!;
                var provider = page.FindControl<SearchablePicker>("QuickTranslateProviderBox")!;
                var model = page.FindControl<ModelPicker>("QuickTranslateModelBox")!;
                var effort = page.FindControl<SearchablePicker>("QuickTranslateEffortBox")!;

                Control[] controls = [tier, provider, model, effort];
                foreach (var c in controls)
                {
                    Assert.True(c.IsEffectivelyVisible);
                    Assert.Equal(280.0, c.Bounds.Width, precision: 1);
                }

                var tierLeft = tier.TranslatePoint(new Point(0, 0), page)!.Value.X;
                var tierRight = tier.TranslatePoint(new Point(tier.Bounds.Width, 0), page)!.Value.X;
                foreach (var c in controls)
                {
                    var left = c.TranslatePoint(new Point(0, 0), page)!.Value.X;
                    var right = c.TranslatePoint(new Point(c.Bounds.Width, 0), page)!.Value.X;
                    Assert.True(System.Math.Abs(left - tierLeft) <= 0.5, $"Left mismatch for {c.Name}: {left} vs {tierLeft}");
                    Assert.True(System.Math.Abs(right - tierRight) <= 0.5, $"Right mismatch for {c.Name}: {right} vs {tierRight}");
                }

                var index = SettingsSearchIndex.Build(tabs);
                Assert.Contains(SettingsSearchIndex.Search(index, Loc.T("Settings_Quick_Effort_Title")),
                    e => e.Target is SettingsRow r && r.Title == Loc.T("Settings_Quick_Effort_Title"));
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    [AvaloniaFact]
    public void SettingsWindowClosingWhileRecordingResumesGlobalHotkey()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settings = services.GetRequiredService<SettingsService>().Settings;
            settings.Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "k", Model = "m" },
            ];
            var hotkey = services.GetRequiredService<GlobalHotkeyService>();
            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(8);
            try
            {
                var tabs = window.FindControl<TabControl>("Tabs")!;
                tabs.SelectedIndex = SettingsValidator.QuickTranslateTab;
                Pump(8);
                var qtPage = window.FindControl<Views.Settings.QuickTranslatePage>("QuickTranslatePageView")!;
                var recordBtn = qtPage.FindControl<IconButton>("RecordHotkeyButton")!;
                var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                Assert.False(vm.IsDirty);
                recordBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(4);
                Assert.True(qtPage.IsRecordingHotkey);
                // Entering hotkey recording must not dirty SettingsViewModel or trigger a Discard prompt on Close.
                Assert.False(vm.IsDirty);

                window.Close();
                Pump(8);

                var suspendedField = typeof(GlobalHotkeyService).GetField("hotkeySuspended",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(suspendedField);
                Assert.False((bool)suspendedField!.GetValue(hotkey)!);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    sealed class RecordingProfileSwitcher(System.Action<string> onSwitch) : IProfileSwitcher
    {
        public bool IsSwitching => false;
        public System.Threading.Tasks.Task<ProfileSwitchResult> SwitchProfileAsync(string name)
        {
            onSwitch(name);
            return System.Threading.Tasks.Task.FromResult(ProfileSwitchResult.Switched);
        }
    }

    [AvaloniaFact]
    public void SpeechPageAudioUrlHintsExemptLoopbackAndValidationErrorsJumpToSpeechTab()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settings = services.GetRequiredService<SettingsService>().Settings;
            settings.Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
            ];

            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                var tabs = window.FindControl<TabControl>("Tabs")!;
                tabs.SelectedIndex = ProviderErrors.SpeechTab;
                Pump(8);

                var page = window.FindControl<Hakata.Views.Settings.SpeechPage>("SpeechPageView")!;
                var speechUrlBox = page.FindControl<TextBox>("SpeechUrlBox")!;
                var soundUrlBox = page.FindControl<TextBox>("SoundUrlBox")!;
                var errorText = window.FindControl<TextBlock>("ErrorText")!;
                var saveBtn = VisualExtensions.GetVisualDescendants(window)
                    .OfType<Button>()
                    .First(b => b.Classes.Contains("dialogPrimary"));

                // Non-loopback plain HTTP triggers PlainHttpWarning; loopback endpoints are exempted.
                speechUrlBox.Text = "http://example.com/v1/audio/transcriptions";
                Pump(4);
                Assert.Equal(Loc.T("Services_Speech_PlainHttpWarning"), vm.SpeechUrlHint);

                speechUrlBox.Text = "http://localhost:8000/v1/audio/transcriptions";
                soundUrlBox.Text = "http://127.0.0.1:8000/v1/audio/speech";
                Pump(4);
                Assert.NotEqual(Loc.T("Services_Speech_PlainHttpWarning"), vm.SpeechUrlHint);
                Assert.NotEqual(Loc.T("Services_Speech_PlainHttpWarning"), vm.SoundUrlHint);

                // Switch away from SpeechTab, set an invalid SpeechUrl (and test dangling SoundProvider), then Save:
                // SettingsWindow stays open and jumps to SpeechTab.
                tabs.SelectedIndex = ProviderErrors.ProvidersTab;
                Pump(4);
                speechUrlBox.Text = "not-a-valid-speech-url";
                Pump(4);
                saveBtn.Command!.Execute(saveBtn.CommandParameter);
                Pump(8);
                Assert.True(window.IsVisible);
                Assert.True(vm.IsError);
                Assert.Equal(ProviderErrors.SpeechTab, tabs.SelectedIndex);
                Assert.False(string.IsNullOrWhiteSpace(errorText.Text));

                // Fix SpeechUrl, set dangling SoundProvider, switch away, and Save -> jumps to SpeechTab again.
                speechUrlBox.Text = "";
                tabs.SelectedIndex = ProviderErrors.ProvidersTab;
                vm.Slots.SoundProvider = "MissingAudioProvider";
                Pump(4);
                saveBtn.Command.Execute(saveBtn.CommandParameter);
                Pump(8);
                Assert.True(window.IsVisible);
                Assert.True(vm.IsError);
                Assert.Equal(ProviderErrors.SpeechTab, tabs.SelectedIndex);
                Assert.Contains("MissingAudioProvider", errorText.Text);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    [Fact]
    public async Task GlossaryAndPresetsTransfer_BomImportAndExportOverwriteTruncation()
    {
        var glossaryJson = GlossaryTransfer.Serialize(
        [
            new GlossaryEntry
            {
                Id = "bom-g1",
                Source = "Hakata",
                Target = "博多",
                Kind = GlossaryRuleKind.TranslateAs,
                From = "en",
                To = "ja",
                Enabled = true,
            },
        ]);
        var presetJson = PresetTransfer.Serialize(
        [
            new TranslationPreset
            {
                Id = "bom-p1",
                Name = "Technical",
                Context = "API docs",
            },
        ]);

        // Transfer parsers strip leading UTF-8 BOM and return empty on BOM-only input.
        var parsedGlossary = GlossaryTransfer.ParseNewEntries("\uFEFF" + glossaryJson, []);
        Assert.Single(parsedGlossary);
        Assert.Equal("Hakata", parsedGlossary[0].Source);
        Assert.Empty(GlossaryTransfer.ParseNewEntries("\uFEFF", []));

        var parsedPresets = PresetTransfer.ParseNewEntries("\uFEFF" + presetJson, []);
        Assert.Single(parsedPresets);
        Assert.Equal("Technical", parsedPresets[0].Name);
        Assert.Empty(PresetTransfer.ParseNewEntries("\uFEFF", []));

        // Export stream truncation clears trailing bytes when overwriting a longer file.
        using (var glossaryStream = new MemoryStream())
        {
            await glossaryStream.WriteAsync(Encoding.UTF8.GetBytes(new string('X', 512)), TestContext.Current.CancellationToken);
            glossaryStream.Position = 0;
            await GlossaryPage.WriteExportAsync(glossaryStream, glossaryJson);
            var written = Encoding.UTF8.GetString(glossaryStream.ToArray());
            Assert.Equal(glossaryJson, written);
            using var doc = JsonDocument.Parse(written);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        }

        using (var presetsStream = new MemoryStream())
        {
            await presetsStream.WriteAsync(Encoding.UTF8.GetBytes(new string('Y', 512)), TestContext.Current.CancellationToken);
            presetsStream.Position = 0;
            await PresetsPage.WriteExportAsync(presetsStream, presetJson);
            var written = Encoding.UTF8.GetString(presetsStream.ToArray());
            Assert.Equal(presetJson, written);
            using var doc = JsonDocument.Parse(written);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        }

        // Page import handlers strip leading UTF-8 BOM before JsonDocument.Parse and handle BOM-only text.
        using var settingsVm = new SettingsViewModel(new SettingsService(new AppSettings { PersistenceDisabled = true }));
        GlossaryPage.ApplyImportedText(settingsVm, "\uFEFF" + glossaryJson);
        Assert.False(settingsVm.IsError);
        Assert.Single(settingsVm.Glossary.Items);

        GlossaryPage.ApplyImportedText(settingsVm, "\uFEFF");
        Assert.True(settingsVm.IsError);
        Assert.Equal(Loc.T("Settings_Glossary_Import_Empty"), settingsVm.Error);

        PresetsPage.ApplyImportedText(settingsVm, "\uFEFF" + presetJson);
        Assert.False(settingsVm.IsError);
        Assert.Contains(settingsVm.Presets.Items, p => p.Name == "Technical");

        PresetsPage.ApplyImportedText(settingsVm, "\uFEFF");
        Assert.True(settingsVm.IsError);
        Assert.Equal(Loc.T("Settings_Presets_Import_Empty"), settingsVm.Error);
    }

    [Fact]
    public void GlossaryViewModel_DraftLanguageAndCaseCommandsReevaluate()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        using var vm = new GlossaryViewModel(new SettingsService(settings));

        var addCalls = 0;
        var updateCalls = 0;
        var clearCalls = 0;
        vm.AddEntryCommand.CanExecuteChanged += (_, _) => addCalls++;
        vm.UpdateEntryCommand.CanExecuteChanged += (_, _) => updateCalls++;
        vm.ClearDraftCommand.CanExecuteChanged += (_, _) => clearCalls++;

        Assert.False(vm.ClearDraftCommand.CanExecute(null));

        vm.DraftFrom = GlossaryViewModel.LanguageChoices.First(l => l.Iso == "en");
        Assert.Equal(1, addCalls);
        Assert.Equal(1, updateCalls);
        Assert.Equal(1, clearCalls);
        Assert.True(vm.ClearDraftCommand.CanExecute(null));

        vm.ClearDraftCommand.Execute(null);
        Assert.False(vm.ClearDraftCommand.CanExecute(null));
        Assert.Equal("", vm.DraftFrom.Iso);

        var prevAdd = addCalls;
        var prevUpdate = updateCalls;
        var prevClear = clearCalls;

        vm.DraftTo = GlossaryViewModel.LanguageChoices.First(l => l.Iso == "ja");
        Assert.Equal(prevAdd + 1, addCalls);
        Assert.Equal(prevUpdate + 1, updateCalls);
        Assert.Equal(prevClear + 1, clearCalls);
        Assert.True(vm.ClearDraftCommand.CanExecute(null));

        vm.DraftTo = GlossaryViewModel.LanguageChoices[0];
        Assert.False(vm.ClearDraftCommand.CanExecute(null));

        prevAdd = addCalls;
        prevUpdate = updateCalls;
        prevClear = clearCalls;

        vm.DraftCaseSensitive = true;
        Assert.Equal(prevAdd + 1, addCalls);
        Assert.Equal(prevUpdate + 1, updateCalls);
        Assert.Equal(prevClear + 1, clearCalls);
        Assert.True(vm.ClearDraftCommand.CanExecute(null));

        vm.ClearDraftCommand.Execute(null);
        Assert.False(vm.DraftCaseSensitive);
        Assert.False(vm.ClearDraftCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void SettingsWindowSearchEnterPassThroughWhenEmptyAndJumpsWhenVisible()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var searchBox = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBox>()
                    .First(t => t.Name == "PART_SearchBox");
                var resultsList = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<ListBox>()
                    .First(l => l.Name == "PART_SearchResults");
                var searchController = Assert.IsType<SettingsSearchController>(
                    typeof(SettingsWindow)
                        .GetField("search", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(window));

                searchBox.Focus();
                Pump(4);
                Assert.False(resultsList.IsVisible);

                // Empty search must not consume Enter in HandleNavigationKeyDown.
                var emptyEnter = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Source = searchBox,
                };
                Assert.False(searchController.HandleNavigationKeyDown(emptyEnter));
                Assert.False(emptyEnter.Handled);

                // Visible search results consume Enter and jump to the matched tab without triggering Save.
                searchBox.Text = "glossary";
                Pump(8);
                Assert.True(resultsList.IsVisible);
                Assert.True(resultsList.ItemCount > 0);
                resultsList.SelectedIndex = -1;

                searchBox.Focus();
                Pump(2);
                var matchEnter = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Source = searchBox,
                };
                searchBox.RaiseEvent(matchEnter);
                Pump(8);

                Assert.True(matchEnter.Handled);
                Assert.True(window.IsVisible);
                Assert.False(vm.IsError && vm.Error == Loc.T("Validation_ProviderRequired"));
                var firstMatch = Assert.IsType<SettingsSearchEntry>(resultsList.Items[0]);
                Assert.Equal(firstMatch.TabIndex, tabs.SelectedIndex);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    [Fact]
    public void GlossaryAndPresetsTransfer_MalformedJsonWhitespaceAndOversizedCaps()
    {
        // BOM + whitespace before array succeeds cleanly.
        var gJson = GlossaryTransfer.Serialize([new GlossaryEntry { Id = "g1", Source = "Alpha", Target = "A", From = "auto", To = "*" }]);
        var gParsed = GlossaryTransfer.ParseNewEntries("\uFEFF  \n\t " + gJson, []);
        var gItem = Assert.Single(gParsed);
        Assert.Equal("", gItem.From);
        Assert.Equal("", gItem.To);

        // Malformed JSON and non-array payloads fail safely without throwing.
        Assert.Empty(GlossaryTransfer.ParseNewEntries("[{\"Source\":\"unterminated\"", []));
        Assert.Empty(PresetTransfer.ParseNewEntries("{\"Name\":\"object-not-array\"}", []));

        using var vm = new SettingsViewModel(new SettingsService(new AppSettings { PersistenceDisabled = true }));
        Assert.ThrowsAny<JsonException>(() => GlossaryPage.ApplyImportedText(vm, "[{\"Source\":\"bad\""));

        GlossaryPage.ApplyImportedText(vm, "{}");
        Assert.True(vm.IsError);
        Assert.Equal(Loc.T("Settings_Glossary_Import_ExpectedArray"), vm.Error);

        // Duplicate id/name skipping + oversized field truncation + maxEntries cap.
        var longName = new string('N', 300);
        var longContext = new string('C', 2000);
        var presetsPayload = PresetTransfer.Serialize(
        [
            new TranslationPreset { Id = "dup-id", Name = "First" },
            new TranslationPreset { Id = "dup-id", Name = "Second" },
            new TranslationPreset { Id = "other-id", Name = "first" },
            new TranslationPreset { Id = "long-id", Name = longName, Context = longContext },
            new TranslationPreset { Id = "over-cap", Name = "OverCap" },
        ]);
        var pParsed = PresetTransfer.ParseNewEntries(presetsPayload, [], maxEntries: 2);
        Assert.Equal(2, pParsed.Count);
        Assert.Equal("First", pParsed[0].Name);
        Assert.Equal(128, pParsed[1].Name.Length);
        Assert.Equal(1000, pParsed[1].Context.Length);
    }

    [AvaloniaFact]
    public void SettingsWindowSearchNoResultsAndNavigationKeys()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var searchBox = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBox>()
                    .First(t => t.Name == "PART_SearchBox");
                var resultsList = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<ListBox>()
                    .First(l => l.Name == "PART_SearchResults");
                var noResults = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBlock>()
                    .First(t => t.Name == "PART_NoResults");
                var searchController = Assert.IsType<SettingsSearchController>(
                    typeof(SettingsWindow)
                        .GetField("search", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(window));

                searchBox.Focus();
                Pump(4);

                // Hidden results: Down/Up/Enter are not handled by search navigation.
                foreach (var key in new[] { Key.Down, Key.Up, Key.Enter })
                {
                    var ev = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = searchBox };
                    Assert.False(searchController.HandleNavigationKeyDown(ev));
                    Assert.False(ev.Handled);
                }

                // Visible results: Down/Up move selection and Escape clears search without closing window.
                searchBox.Text = "glossary";
                Pump(8);
                Assert.True(resultsList.IsVisible);
                Assert.True(resultsList.ItemCount > 0);
                var downEv = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down, Source = searchBox };
                Assert.True(searchController.HandleNavigationKeyDown(downEv));
                Assert.True(downEv.Handled);
                var upEv = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up, Source = searchBox };
                Assert.True(searchController.HandleNavigationKeyDown(upEv));
                Assert.True(upEv.Handled);
                Assert.Equal(0, resultsList.SelectedIndex);

                var escEv = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = searchBox };
                searchBox.RaiseEvent(escEv);
                Pump(4);
                Assert.True(window.IsVisible);
                Assert.Equal("", searchBox.Text);

                // Active non-matching search ("No results"): pressing Enter in search box must NOT save/validate/close Settings.
                searchBox.Text = "zzzzz_nonexistent_setting_query";
                Pump(8);
                Assert.False(resultsList.IsVisible);
                Assert.True(noResults.IsVisible);

                searchBox.Focus();
                Pump(2);
                var noMatchEnter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = searchBox };
                searchBox.RaiseEvent(noMatchEnter);
                Pump(8);
                Assert.True(window.IsVisible);
                Assert.True(noMatchEnter.Handled);
                Assert.Equal("", vm.Error);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });
    }

    sealed class ControllableSettingsHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handle(request, cancellationToken);
    }

    [AvaloniaFact]
    public async Task AboutPageProgressRetryUpdaterDedupWizardAndCancelOnClose()
    {
        await WithTempHomeAsync(async _ =>
        {
            var blockCheck = false;
            TaskCompletionSource checkStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<HttpResponseMessage> releaseCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken capturedCheckCt = default;
            var nextResponse = new Func<HttpResponseMessage>(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));

            var handler = new ControllableSettingsHttpHandler(async (req, ct) =>
            {
                if (req.RequestUri?.Host == "api.github.com")
                {
                    capturedCheckCt = ct;
                    if (blockCheck)
                    {
                        checkStarted.TrySetResult();
                        return await releaseCheck.Task.WaitAsync(ct);
                    }
                    return nextResponse();
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var collection = new ServiceCollection();
            collection.AddHakata();
            collection.AddSingleton(new HttpClient(handler));
            using var services = collection.BuildServiceProvider();

            var settingsSvc = services.GetRequiredService<SettingsService>();
            settingsSvc.Mutate(s =>
            {
                s.OnboardingCompleted = true;
                s.TargetLang = "en";
                // the handler answers with one release; a beta build would ask for the list of releases by default
                s.UpdateChannel = UpdateChannel.Stable;
                s.Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }];
            });

            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                // 1. Open SettingsWindow from MainWindow header button.
                var headerView = main.FindControl<Hakata.Views.Main.MainHeader>("HeaderView")!;
                var settingsBtn = VisualExtensions.GetVisualDescendants(headerView)
                    .OfType<IconButton>()
                    .First(b => b.Label == Loc.T("Common_Settings"));
                settingsBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(10);

                var settingsWin = Assert.Single(main.OwnedWindows.OfType<SettingsWindow>());
                var settingsVm = Assert.IsType<SettingsViewModel>(settingsWin.DataContext);
                var tabs = settingsWin.FindControl<TabControl>("Tabs")!;
                var aboutTab = settingsWin.FindControl<Control>("AboutTab")!;
                Assert.True(aboutTab.IsVisible);

                tabs.SelectedItem = aboutTab;
                Pump(8);

                var aboutPage = settingsWin.FindControl<AboutPage>("AboutPageView")!;
                var progressBar = VisualExtensions.GetVisualDescendants(aboutPage).OfType<ProgressBar>().First();
                var checkBtn = VisualExtensions.GetVisualDescendants(aboutPage)
                    .OfType<IconButton>()
                    .First(b => b.Command == settingsVm.About.CheckCommand);

                Assert.False(progressBar.IsVisible);
                Assert.True(checkBtn.IsEnabled);
                Assert.Equal(Loc.T("Settings_About_CheckUpdates_Label"), checkBtn.Label);

                // 2. While IsChecking is true, ProgressBar is visible and Check button is disabled; failure flips button to Retry.
                blockCheck = true;
                var failedCheckTask = settingsVm.About.CheckCommand.ExecuteAsync(null);
                await WithTimeout(checkStarted.Task, "about page check started");
                Pump(4);

                Assert.True(settingsVm.About.IsChecking);
                Assert.True(progressBar.IsVisible);
                Assert.False(checkBtn.IsEnabled);

                releaseCheck.SetResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                await WithTimeout(failedCheckTask, "about page failed check completed");
                Pump(6);

                Assert.False(settingsVm.About.IsChecking);
                Assert.False(progressBar.IsVisible);
                Assert.True(checkBtn.IsEnabled);
                Assert.True(settingsVm.About.StatusIsError);
                Assert.Equal(Loc.T("Footer_Retry"), checkBtn.Label);
                Assert.Equal(Loc.T("Footer_Retry"), Avalonia.Automation.AutomationProperties.GetName(checkBtn));

                // 3. Finding an update opens UpdaterWindow once, syncs Chrome.HasUpdate, and ShowDetails activates instead of stacking.
                blockCheck = false;
                nextResponse = () => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"tag_name\":\"v99.0.0\",\"html_url\":\"https://github.com/hakata-project/hakata/releases/tag/v99.0.0\",\"body\":\"Release notes\"}",
                        Encoding.UTF8,
                        "application/json"),
                };
                await settingsVm.About.CheckCommand.ExecuteAsync(null);
                Pump(10);

                Assert.Single(settingsWin.OwnedWindows.OfType<UpdaterWindow>());
                Assert.Equal("99.0.0", settingsSvc.DiscoveredUpdate?.Tag);
                Assert.True(main.ViewModel.Chrome.HasUpdate);

                settingsVm.About.ShowDetailsCommand.Execute(null);
                Pump(6);
                Assert.Single(settingsWin.OwnedWindows.OfType<UpdaterWindow>());

                foreach (var updater in settingsWin.OwnedWindows.OfType<UpdaterWindow>().ToList())
                    updater.Close();
                Pump(6);

                // 4. SettingsWindow -> Setup Wizard launches OnboardingWindow and syncs completed state back to MainWindow.
                tabs.SelectedIndex = 0;
                Pump(8);
                var providersPage = settingsWin.FindControl<ProvidersPage>("ProvidersPageView")!;
                var wizardBtn = VisualExtensions.GetVisualDescendants(providersPage)
                    .OfType<IconButton>()
                    .First(b => b.Label == Loc.T("Settings_Providers_Wizard_Label"));
                wizardBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(12);

                Assert.False(settingsWin.IsVisible);
                var onboardingWin = Assert.Single(main.OwnedWindows.OfType<OnboardingWindow>());
                var onboardingVm = Assert.IsType<OnboardingViewModel>(onboardingWin.DataContext);
                Assert.Single(onboardingVm.AddedProviders);

                // Advance Step 0 -> Step 1 -> Step 2, change target language to "de", and finish.
                await onboardingVm.NextCommand.ExecuteAsync(null);
                Pump(4);
                Assert.Equal(1, onboardingVm.Step);
                await onboardingVm.NextCommand.ExecuteAsync(null);
                Pump(4);
                Assert.Equal(2, onboardingVm.Step);
                onboardingVm.SelectedTargetLang = onboardingVm.TargetLangChoices.First(l => l.Iso == "de");
                await onboardingVm.NextCommand.ExecuteAsync(null);
                Pump(10);

                Assert.False(onboardingWin.IsVisible);
                Assert.Equal("de", settingsSvc.Settings.TargetLang);
                Assert.Equal("de", main.ViewModel.TargetSelected?.Iso);

                // 5. Closing SettingsWindow cancels an in-flight About check and disposes AboutViewModel quietly.
                blockCheck = true;
                checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseCheck = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                capturedCheckCt = default;

                settingsBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(10);
                var settingsWin2 = Assert.Single(main.OwnedWindows.OfType<SettingsWindow>());
                var settingsVm2 = Assert.IsType<SettingsViewModel>(settingsWin2.DataContext);
                var inFlight = settingsVm2.About.CheckCommand.ExecuteAsync(null);
                await WithTimeout(checkStarted.Task, "second settings check started");
                settingsWin2.Close();
                Pump(6);

                Assert.True(capturedCheckCt.IsCancellationRequested);
                await WithTimeout(inFlight, "second settings check stopped on close");
                Assert.False(settingsVm2.About.StatusIsError);
            }
            finally
            {
                foreach (var owned in main.OwnedWindows.ToList())
                    owned.Close();
                main.ForceClose();
            }
        });
    }
}
