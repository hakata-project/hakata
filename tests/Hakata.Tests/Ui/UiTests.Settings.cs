using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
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
                Assert.Equal("Ctrl+Alt+T", box.Text);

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
                Assert.Equal("Ctrl+Alt+T", box.Text);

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
}
