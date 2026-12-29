using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Material.Icons;
using Velopack;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    /// <summary>The settings dialog reopens on the tab it was last saved on (UX-IMPROVEMENTS L4);
    /// a first run always opens on Providers, where the About tab is hidden.</summary>
    [AvaloniaFact]
    public async Task SettingsTabMemory()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var withProvider = new SettingsService(new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            SettingsTab = 3,
        });
        var vm = new SettingsViewModel(withProvider, http);
        Assert.True(!vm.IsFirstRun && vm.SettingsTab == 3, "settings tab: a stored tab opens the dialog on it");

        var firstRun = new SettingsViewModel(new SettingsService(new AppSettings { SettingsTab = 3 }), http);
        Assert.True(firstRun.IsFirstRun && firstRun.SettingsTab == 0,
            "settings tab: first run always opens on Providers");

        await WithTempHomeAsync(home =>
        {
            var svc = new SettingsService(new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            });
            var saver = new SettingsViewModel(svc, http);
            saver.SettingsTab = 5; // the Presets tab
            var closed = false;
            saver.CloseRequested += (_, _) => closed = true;
            saver.SaveCommand.Execute(null);
            Assert.True(closed && svc.Settings.SettingsTab == 5, "settings tab: Save remembers the tab the dialog closed on");
            Assert.True(SettingsService.Load().SettingsTab == 5, "settings tab: the remembered tab survives a reload from disk");
            return Task.CompletedTask;
        });
    }

    /// <summary>A file the app cannot read is kept beside its own name, never replaced by defaults.</summary>
    [Fact]
    public void UnreadableFiles()
    {
        WithTempHome(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{ not json");
            var loaded = SettingsService.Load();
            Assert.True(loaded.Providers.Count == 0, "settings: a corrupt file loads as defaults");
            Assert.True(File.Exists(Path.Combine(dir, "settings.json.bad")) && !File.Exists(Path.Combine(dir, "settings.json")),
                "settings: the corrupt file is kept beside the original name");
            Assert.True(loaded.RecoveryNotice is { Length: > 0 }, "settings: the recovery is reported");

            // a settings file that is merely unreadable right now is not moved and not overwritten
            if (!OperatingSystem.IsWindows())
            {
                File.Move(Path.Combine(dir, "settings.json.bad"), Path.Combine(dir, "settings.json"));
                var deniedSettings = Path.Combine(dir, "settings.json");
                File.SetUnixFileMode(deniedSettings, UnixFileMode.None);
                try
                {
                    var denied = SettingsService.Load();
                    Assert.True(denied.PersistenceDisabled && File.Exists(deniedSettings) && !File.Exists(deniedSettings + ".bad"),
                        "settings: a denied file is left alone and writing is disabled");
                    new SettingsService(denied).Save();
                    Assert.True(File.GetUnixFileMode(deniedSettings) == UnixFileMode.None,
                        "settings: a disabled store is not overwritten by defaults");
                }
                finally
                {
                    File.SetUnixFileMode(deniedSettings, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }

            // a database this run cannot open is moved aside, so its rows survive the next save
            File.WriteAllText(Path.Combine(dir, "history.db"), "this is not a database");
            var history = new History(dir);
            history.Load();
            Assert.True(history.Entries.Count == 0, "history: an unreadable database loads empty");
            Assert.True(File.Exists(Path.Combine(dir, "history.db.unreadable")), "history: the unreadable database is kept");
            Assert.True(history.RecoveryNotice is not null && history.RecoveryNotice.Contains("history.db.unreadable"),
                "history: the recovery is reported");
            history.Add(new HistoryEntry { Source = "a", Output = "b", From = "en", To = "de" });
            var resumed = new History(dir);
            resumed.Load();
            Assert.True(resumed.Entries.Count == 1, $"history: writing resumes in a fresh database ({resumed.Entries.Count})");

            // a second corrupt store gets the next free name, never overwriting the first
            File.WriteAllText(Path.Combine(dir, "history.db"), "still not a database");
            var again = new History(dir);
            again.Load();
            Assert.True(File.Exists(Path.Combine(dir, "history.db.unreadable-2"))
                  && File.ReadAllText(Path.Combine(dir, "history.db.unreadable")) == "this is not a database",
                "history: a second unreadable store keeps the first recovery candidate");

            // a store that is merely unreadable right now (denied permissions) is not moved and not written
            if (!OperatingSystem.IsWindows())
            {
                var deniedDir = Path.Combine(dir, "denied");
                Directory.CreateDirectory(deniedDir);
                var deniedPath = Path.Combine(deniedDir, "history.db");
                File.WriteAllText(deniedPath, "not a database, and unreadable");
                File.SetUnixFileMode(deniedPath, UnixFileMode.None);
                try
                {
                    var denied = new History(deniedDir);
                    denied.Load();
                    Assert.True(File.Exists(deniedPath) && !File.Exists(deniedPath + ".unreadable"),
                        "history: a denied store is left at its name, nothing moved aside");
                    Assert.True(denied.RecoveryNotice is { Length: > 0 } && denied.RecoveryNotice.Contains("not saved"),
                        "history: a denied store reports that writing is disabled");
                    var deniedWrite = new History(deniedDir);
                    deniedWrite.Load();
                    deniedWrite.Add(new HistoryEntry { Source = "x", Output = "y" });
                    Assert.True(File.GetUnixFileMode(deniedPath) == UnixFileMode.None,
                        "history: a denied store is not overwritten by defaults");
                }
                finally
                {
                    File.SetUnixFileMode(deniedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }

            // a folder name carrying a ";" is a path, not extra connection keywords
            var odd = Path.Combine(dir, "home;weird");
            var oddHistory = new History(odd);
            oddHistory.Load();
            oddHistory.Add(new HistoryEntry { Source = "x", Output = "y" });
            var oddAgain = new History(odd);
            oddAgain.Load();
            Assert.True(oddAgain.Entries.Count == 1 && oddAgain.Entries[0].Source == "x",
                "history: a path with a semicolon is not read as connection keywords");
        });
    }

    /// <summary>Issue #0015: a settings file with null graphs loads usable instead of NRE-ing consumers.</summary>
    [Fact]
    public void SettingsNullGraphs()
    {
        WithTempHome(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                "{\"providers\":[null,null],\"options\":null}");
            var loaded = SettingsService.Load();
            Assert.True(loaded.Providers is { Count: 0 }, "settings: null provider entries are dropped");
            Assert.True(loaded.Options is not null, "settings: null options become defaults");
            Assert.True(loaded.Route(QualityTier.Standard) is not null, "settings: Route works on the normalized settings");
            Assert.True(!loaded.HasProvider, "settings: HasProvider survives the normalization");

            var nulled = JsonSerializer.Deserialize<AppSettings>("{\"providers\":null,\"options\":null}", AppJson.Options)!;
            SettingsService.Normalize(nulled);
            Assert.True(nulled.Providers is { Count: 0 } && nulled.Options is not null,
                "settings: null graphs normalize to defaults");

            // field-level nulls: every string a consumer dereferences comes back usable
            var fields = JsonSerializer.Deserialize<AppSettings>(
                "{\"Providers\":[{\"Name\":null,\"BaseUrl\":null,\"ApiKey\":null,\"Model\":null}],"
                + "\"Options\":{\"Context\":null,\"Preset\":null,\"Presets\":[null]}}", AppJson.Options)!;
            SettingsService.Normalize(fields);
            var provider = fields.Providers[0];
            Assert.True(provider.Name == "" && provider.BaseUrl == "" && provider.Model == "" && provider.ApiKey == "",
                "settings: null provider fields normalize to empty strings");
            Assert.True(fields.Options.Context == "" && fields.Options.Preset == "" && fields.Options.Presets.Count == 0,
                "settings: null option fields normalize to empty strings");
        });
    }

    /// <summary>Deleting a preset is one accidental click away from the context box, so it asks first.</summary>
    [AvaloniaFact]
    public void PresetDeleteAsks()
    {
        WithTempHome(dir =>
        {
            var settings = new AppSettings();
            settings.Options.Presets.Add(new TranslationPreset { Name = "Minecraft Gaming", Context = "blocks and mobs" });
            var vm = new PresetsViewModel(new SettingsService(settings));
            vm.SelectedPreset = vm.Items[0];

            vm.DeletePresetCommand.Execute(null);
            Assert.True(vm.Items.Count == 1 && vm.DeleteArmed && vm.DeleteText == "Confirm?",
                "presets: delete asks before removing the preset");
            vm.DeletePresetCommand.Execute(null);
            Assert.True(vm.Items.Count == 0 && !vm.DeleteArmed, "presets: the second delete removes the preset");
        });
    }

    /// <summary>Selecting through the picker (the combo binds Items) must apply the preset, and the
    /// selection must survive a settings reload - Reload syncs Items in place, never with a Reset,
    /// because Avalonia clears a bound SelectedItem on a Reset.</summary>
    [AvaloniaFact]
    public void PresetPickerSelectionApplies()
    {
        var settings = new AppSettings();
        var gaming = new TranslationPreset { Name = "Gaming", Context = "in-game", Formality = Formality.Informal };
        var universal = new TranslationPreset { Name = "Universal", Context = "general" };
        settings.Options.Presets.AddRange([gaming, universal]);

        var vm = new PresetsViewModel(new SettingsService(settings));
        Assert.True(vm.Items.Count == 2 && vm.Items[0] == gaming, "presets: the picker lists presets in stored order");

        vm.SelectedPreset = vm.Items[1];
        Assert.True(settings.Options.Preset == universal.Id && settings.Options.ActivePreset == universal,
            "presets: picking a preset applies it and stores the id");

        vm.SelectedPreset = vm.Items[0];
        Assert.True(settings.Options.Preset == gaming.Id && settings.Options.Formality == Formality.Informal,
            "presets: picking another preset applies its options");
        var resets = 0;
        vm.Items.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };
        vm.Reload();
        Assert.True(resets == 0, "presets: Reload never fires a Reset on the picker list");
        Assert.True(vm.SelectedPreset == gaming && settings.Options.ActivePreset == gaming,
            "presets: the selection survives a settings reload");
    }

    /// <summary>Presets are option bundles keyed by id: selecting applies them, the chrome sees real edits.</summary>
    [AvaloniaFact]
    public void PresetUpgradeCases()
    {
        WithTempHome(dir =>
        {

            // selecting a preset applies its five options and stores the id, not the name
            var settings = new AppSettings();
            var legal = new TranslationPreset
            {
                Name = "Legal contract",
                Context = "defined terms stay exact",
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
                Style = Style.Literal,
                SpeakerGender = Gender.Female,
                AddresseeGender = Gender.Male,
            };
            settings.Options.Presets.Add(legal);
            var applied = 0;
            var vm = new PresetsViewModel(new SettingsService(settings), () => applied++);
            vm.SelectedPreset = legal;
            Assert.True(settings.Options.Formality == Formality.Formal && settings.Options.Complexity == Complexity.Complex
                  && settings.Options.Style == Style.Literal && settings.Options.SpeakerGender == Gender.Female
                  && settings.Options.AddresseeGender == Gender.Male && settings.Options.Preset == legal.Id && applied == 1,
                "presets: selecting a preset applies its options and stores the id");

            // right after applying nothing is modified; a hand edit through the chrome changes that
            var chrome = new ChromeViewModel(new SettingsService(settings), _ => { }, () => { });
            Assert.True(!vm.IsModified, "presets: a freshly applied preset is not modified");
            var raised = 0;
            chrome.OptionsEdited += () => raised++;
            chrome.FormalityIndex = (int)settings.Options.Formality;
            Assert.True(raised == 0 && !vm.IsModified, "presets: a no-op option write raises nothing and stays unmodified");
            chrome.ComplexityIndex = (int)Complexity.Simple;
            Assert.True(raised == 1 && vm.IsModified, "presets: a real option change through the chrome marks the preset modified");

            // rename keeps the id and the selection; a duplicate name is refused without adding anything
            var idBefore = legal.Id;
            vm.NewPresetName = "Contract";
            vm.RenamePresetCommand.Execute(null);
            Assert.True(legal.Name == "Contract" && legal.Id == idBefore && vm.SelectedPreset == legal && vm.NewPresetName == "",
                "presets: rename keeps the id and the selection");
            var reported = "";
            var vm2 = new PresetsViewModel(new SettingsService(settings), null, m => reported = m);
            var other = new TranslationPreset { Name = "Other" };
            vm2.Items.Add(other);
            settings.Options.Presets.Add(other);
            vm2.SelectedPreset = legal;
            vm2.NewPresetName = "OTHER";
            vm2.RenamePresetCommand.Execute(null);
            Assert.True(reported == "A preset with that name already exists" && legal.Name == "Contract" && vm2.Items.Count == 2,
                "presets: a duplicate rename is refused without adding a preset");

            // adding a preset captures the live tone options, so selecting the new row cannot wipe them (#0078)
            var cap = new AppSettings { Options = { Formality = Formality.Formal, Complexity = Complexity.Complex,
                Style = Style.Creative, SpeakerGender = Gender.Female, AddresseeGender = Gender.Male } };
            var capVm = new PresetsViewModel(new SettingsService(cap));
            capVm.NewPresetName = "Snapshot";
            capVm.AddPresetCommand.Execute(null);
            var snapshot = capVm.SelectedPreset!;
            Assert.True(snapshot.Name == "Snapshot" && snapshot.Formality == Formality.Formal && snapshot.Complexity == Complexity.Complex
                  && snapshot.Style == Style.Creative && snapshot.SpeakerGender == Gender.Female && snapshot.AddresseeGender == Gender.Male
                  && cap.Options.Formality == Formality.Formal && cap.Options.Complexity == Complexity.Complex
                  && cap.Options.Style == Style.Creative && cap.Options.SpeakerGender == Gender.Female
                  && cap.Options.AddresseeGender == Gender.Male && !capVm.IsModified,
                "presets: add captures the live options and selecting the new preset changes nothing");

            // the Settings tab's list is management only: browsing it must not change the live options
            var manageSettings = new AppSettings { Options = { Formality = Formality.Informal } };
            var managePreset = new TranslationPreset { Name = "Formal one", Formality = Formality.Formal };
            manageSettings.Options.Presets.Add(managePreset);
            var manage = new PresetsViewModel(new SettingsService(manageSettings), null, null, manageOnly: true);
            manage.SelectedPreset = managePreset;
            Assert.True(manageSettings.Options.Formality == Formality.Informal && manageSettings.Options.Preset == "",
                "presets: the manage-only list selects without applying or activating");

            // applying a preset goes through the one write path, so the bundle is on disk without a window close
            var applySvc = new SettingsService(new AppSettings());
            applySvc.Save(); // the file exists from the start, so a missing save is a failed check, not a crash
            var formal = new TranslationPreset { Name = "Formal", Formality = Formality.Formal };
            applySvc.Settings.Options.Presets.Add(formal);
            var applyVm = new PresetsViewModel(applySvc);
            applyVm.SelectedPreset = formal;
            var appliedSettings = SettingsService.Load();
            Assert.True(appliedSettings.Options.Formality == Formality.Formal
                  && appliedSettings.Options.Preset == formal.Id,
                "presets: applying a preset saves the option bundle and its id to settings.json immediately");

            // the context box writes through the same path
            var contextSvc = new SettingsService(new AppSettings());
            contextSvc.Save();
            var contextVm = new PresetsViewModel(contextSvc);
            contextVm.Context = "a museum placard";
            var contextSettings = SettingsService.Load();
            Assert.True(contextSettings.Options.Context == "a museum placard",
                "presets: a context edit is saved to settings.json immediately");

            // a nameless import entry is skipped instead of landing as a blank row
            var importVm = new PresetsViewModel(new SettingsService(new AppSettings()));
            Assert.True(importVm.MergeJson("[{\"id\":\"x\"}]") == 0 && importVm.Items.Count == 0,
                "presets: importing an entry without a name adds no row");
            Assert.True(importVm.MergeJson("[{\"id\":\"y\",\"name\":\"   \"}]") == 0 && importVm.Items.Count == 0,
                "presets: importing a whitespace-only name adds no row");

            // presets are universal: no language pair is stored on them or their JSON
            var presetJson = mover0Json();
            Assert.True(!presetJson.Contains("\"from\"", StringComparison.OrdinalIgnoreCase)
                  && !presetJson.Contains("\"to\"", StringComparison.OrdinalIgnoreCase),
                "presets: preset JSON carries no From/To language fields");
            static string mover0Json()
            {
                var s = new AppSettings();
                s.Options.Presets.Add(new TranslationPreset { Name = "P", Context = "c" });
                return new PresetsViewModel(new SettingsService(s)).ToJson();
            }

            // move up/down reorders both lists and keeps the selection
            var msettings = new AppSettings();
            var a = new TranslationPreset { Name = "A" };
            var b = new TranslationPreset { Name = "B" };
            var c = new TranslationPreset { Name = "C" };
            msettings.Options.Presets.AddRange([a, b, c]);
            var mover = new PresetsViewModel(new SettingsService(msettings));
            mover.SelectedPreset = c;
            mover.MoveUpCommand.Execute(null);
            Assert.True(mover.Items.SequenceEqual(msettings.Options.Presets)
                  && mover.Items.Select(p => p.Name).SequenceEqual(["A", "C", "B"]) && mover.SelectedPreset == c,
                "presets: move up reorders both lists and keeps the selection");
            mover.MoveDownCommand.Execute(null);
            Assert.True(mover.Items.Select(p => p.Name).SequenceEqual(["A", "B", "C"]) && mover.SelectedPreset == c,
                "presets: move down restores the order and keeps the selection");

            // ToJson/MergeJson round-trip adds only new entries and returns the added count
            var export = mover.ToJson();
            var target = new PresetsViewModel(new SettingsService(new AppSettings()));
            var added = target.MergeJson(export);
            Assert.True(added == 3 && target.Items.Count == 3 && target.Items.All(p => p.Id.Length == 32),
                "presets: merge adds every new entry, gives ids, and returns the count");
            Assert.True(target.MergeJson(export) == 0 && target.Items.Count == 3,
                "presets: merging the same json again adds nothing");
            var collision = JsonSerializer.Serialize(new[] { new TranslationPreset { Name = "a" } }, AppJson.Options);
            Assert.True(target.MergeJson(collision) == 0 && target.Items.Count == 3,
                "presets: a name collision (ignore case) is not merged");
            Assert.True(target.MergeJson("{ not json") == 0, "presets: garbage json merges as zero");

            // a Preset that is not an id selects nothing; normalize clears the dangling value
            var named = new AppSettings();
            var namedPreset = new TranslationPreset { Name = "Minecraft Gaming", Context = "blocks and mobs" };
            named.Options.Presets.Add(namedPreset);
            named.Options.Preset = "Minecraft Gaming";
            Assert.True(named.Options.ActivePreset is null && named.Options.ActiveContext == "",
                "presets: a Preset that is not an id selects no preset");
            SettingsService.Normalize(named);
            Assert.True(named.Options.Preset == "" && named.Options.ActivePreset is null,
                "presets: normalize clears a preset value that matches no preset id");
        });
    }

    /// <summary>A fresh install gets the four starter presets; an existing file without presets gets none.</summary>
    [Fact]
    public void PresetStarterCases()
    {
        WithTempHome(dir =>
        {
            var fresh = SettingsService.Load(); // no settings.json exists yet
            var names = fresh.Options.Presets.Select(p => p.Name).ToList();
            Assert.True(fresh.Options.Presets.Count == 4
                  && names.Contains("In-game chat") && names.Contains("Legal contract")
                  && names.Contains("Academic abstract") && names.Contains("Customer support reply")
                  && fresh.Options.Presets.All(p => p.Id.Length == 32),
                "presets: a fresh install seeds the four starter presets with ids");
            var legal = fresh.Options.Presets.First(p => p.Name == "Legal contract");
            Assert.True(legal.Formality == Formality.Formal && legal.Complexity == Complexity.Complex && legal.Style == Style.Literal,
                "presets: the legal starter carries formal/complex/literal");

            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"Options\":{\"Context\":\"a restaurant menu\"}}");
            var existing = SettingsService.Load();
            Assert.True(existing.Options.Presets.Count == 0 && existing.Options.ActiveContext == "a restaurant menu",
                "presets: an existing settings file without presets loads none");
        });
    }

    [Fact]
    public void SettingsRoundTrip()
    {
        const string settingsJson = """
        {
          "Providers": [
            { "Name": "openai", "BaseUrl": "https://api.openai.com/v1", "ApiKey": "sk-test", "Model": "gpt-4o-mini" }
          ],
          "BasicModel": "",
          "StandardModel": "",
          "BestModel": "",
          "SourceLang": "en",
          "TargetLang": "de",
          "Theme": "dark",
          "OptionsVisible": true,
          "SidebarVisible": true,
          "Tier": "Best",
          "Options": {
            "Formality": "formal",
            "Complexity": "complex",
            "Style": "literal",
            "SpeakerGender": "female",
            "AddresseeGender": "unknown",
            "Context": "a restaurant menu"
          }
        }
        """;
        var s = JsonSerializer.Deserialize<AppSettings>(settingsJson, AppJson.Options)!;
        Assert.True(s.Theme == ThemeMode.Dark && s.Tier == QualityTier.Best, "settings: enums load");
        Assert.True(s.Options.Formality == Formality.Formal && s.Options.Complexity == Complexity.Complex &&
              s.Options.Style == Style.Literal && s.Options.SpeakerGender == Gender.Female &&
              s.Options.AddresseeGender == Gender.Unknown, "settings: option enum values load");
        Assert.True(s.Options.Context == "a restaurant menu" && s.OptionsVisible, "settings: fields stay intact");
        Assert.True(s.Options.Presets.Count == 0 && s.Options.ActiveContext == "a restaurant menu",
            "settings: options load without presets");
        Assert.True(s.Transliteration, "settings: a file without the field keeps transliteration on");
        Assert.True(!s.TransliterationOnUiLanguage,
            "settings: a file without the field leaves text in the interface language unromanised");
        Assert.True(s.TransliterationMaxChars == 400 && s.WantsTransliteration("short"),
            "settings: a file without the limit gets the default and transliterates short text");
        Assert.True(!s.WantsTransliteration(new string('あ', 401)) && s.WantsTransliteration(new string('あ', 400)),
            "settings: the character limit cuts off long sources");
        Assert.True(s.SpeechPricePerMinute == 0 && s.SoundPricePerMChars == 0,
              "settings: a file without the manual speech prices leaves them unset");
        s.Transliteration = false;
        Assert.True(!s.WantsTransliteration("short"), "settings: the switch off beats any limit");
        s.Transliteration = true;
        s.TransliterationMaxChars = 0;
        Assert.True(!s.WantsTransliteration("short"), "settings: a limit of zero turns transliteration off");
        s.TransliterationMaxChars = 400;

        s.SpeechPricePerMinute = 12;
        s.SoundPricePerMChars = 30;
        var mcPreset = new TranslationPreset { Name = "Minecraft Gaming", Context = "blocks and mobs" };
        s.Options.Presets.Add(mcPreset);
        s.Options.Preset = mcPreset.Id;

        var rewritten = JsonSerializer.Serialize(s, AppJson.Options);
        var back = JsonSerializer.Deserialize<AppSettings>(rewritten, AppJson.Options)!;
        Assert.True(back.Theme == ThemeMode.Dark && back.Options.Style == Style.Literal, "settings: enums round-trip");
        Assert.True(rewritten.Contains("\"Theme\": \"dark\"") && rewritten.Contains("\"Style\": \"literal\"")
              && rewritten.Contains("\"Tier\": \"best\""),
            "settings: enums written as lowercase tokens");
        Assert.True(back.Options.Presets.Count == 1 && back.Options.ActiveContext == "blocks and mobs",
            "settings: presets round-trip");
        Assert.True(back.SpeechPricePerMinute == 12 && back.SoundPricePerMChars == 30,
            "settings: the manual speech prices round-trip");

        WithTempHome(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), settingsJson);
            var loaded = SettingsService.Load();
            Assert.True(loaded.Theme == ThemeMode.Dark && loaded.Options.Style == Style.Literal,
                "settings: settings.json loads from disk");
            Assert.True(loaded.Providers.Count == 1 && loaded.Providers[0].ApiKey == "sk-test"
                  && loaded.Providers[0].BaseUrl == "https://api.openai.com/v1" && loaded.Providers[0].Model == "gpt-4o-mini",
                "settings: the provider list loads from disk");

            loaded.Options.Style = Style.Creative;
            new SettingsService(loaded).Save();
            var saved = SettingsService.Load();
            Assert.True(saved.Options.Style == Style.Creative && saved.Options.Formality == Formality.Formal && saved.Tier == QualityTier.Best,
                "settings: SettingsService.Save round-trips");

            loaded.Transliteration = false;
            loaded.TransliterationMaxChars = 900;
            loaded.TransliterationOnSource = false;
            loaded.TransliterationOnUiLanguage = true;
            new SettingsService(loaded).Save();
            var switched = SettingsService.Load();
            Assert.True(!switched.Transliteration && switched.TransliterationMaxChars == 900 && !switched.TransliterationOnSource,
                "settings: transliteration switch, limit and source toggle survive a save");
            Assert.True(switched.TransliterationOnUiLanguage,
                "settings: the interface-language transliteration toggle survives a save");
            Assert.True(switched.SaveExtras, "settings: keeping extras in history defaults to on");
            loaded.SaveExtras = false;
            new SettingsService(loaded).Save();
            Assert.True(!SettingsService.Load().SaveExtras, "settings: the extras-in-history switch survives a save");
            Assert.True(!File.Exists(Path.Combine(dir, "settings.json.tmp")),
                "settings: an atomic save leaves no temp file");

            // off Windows the key file is created 0600 and the app-owned dir 0700
            if (!OperatingSystem.IsWindows())
            {
                Assert.True((File.GetUnixFileMode(Path.Combine(dir, "settings.json")) & UnixFileMode.UserRead | UnixFileMode.UserWrite) != 0
                      && (File.GetUnixFileMode(Path.Combine(dir, "settings.json")) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                    "settings: settings.json is readable by its owner only");

                // a settings.json that arrived 0644 (copied in from elsewhere) is narrowed on load
                var wide = Path.Combine(dir, "settings.json");
                File.SetUnixFileMode(wide, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                SettingsService.Load();
                Assert.True((File.GetUnixFileMode(wide) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                    "settings: a 0644 settings.json is narrowed to 0600 by Load");
            }

            // a crafted entry id may not walk out of the sound-cache folder
            var cache = new SoundCache(Path.Combine(dir, "sound-cache"));
            var key = SoundCache.Key("a", "b", "c", "d", "e");
            cache.Put("..\\evil", key, [1, 2], "audio/mpeg");
            var clips = Directory.GetFiles(Path.Combine(dir, "sound-cache"), "*.audio");
            var escaped = Directory.GetFiles(dir, "*.audio");
            Assert.True(clips.Length == 1 && escaped.Length == 0
                  && cache.Get("..\\evil", key) is { Audio: [1, 2] },
                "sound cache: an entry id with separators stays inside the folder");
            if (!OperatingSystem.IsWindows())
                Assert.True((File.GetUnixFileMode(clips[0]) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                    "sound cache: clips are owner-only off Windows");

            // pruning is not a licence over the whole folder: a file the cache did not write stays
            var foreign = Path.Combine(dir, "sound-cache", "holiday.audio");
            File.WriteAllText(foreign, "not ours");
            cache.Prune([]);
            Assert.True(File.Exists(foreign) && cache.Get("..\\evil", key) is null,
                "sound cache: prune deletes only files it wrote");

            // the playback clip is written into the app dir owner-only, and a clip the decoder rejects is deleted, not left behind
            var player = new SpeechPlayer(loaded);
            try { player.Play([1, 2, 3], "audio/mpeg"); } catch (Exception) { /* no sound card in the harness */ }
            Assert.True(Directory.GetFiles(dir, "hakata-speech-*").Length == 0,
                "speech: a clip the decoder cannot open is deleted, not left in the app dir");
            if (!OperatingSystem.IsWindows())
            {
                // a decodable header plays (or fails at the device) but the file mode is already owner-only at creation
                var wav = Wav.FromPcm(new byte[3200], 16000, 1, 16);
                try { player.Play(wav, "audio/wav"); } catch (Exception) { }
                Assert.True(Directory.GetFiles(dir, "hakata-speech-*").Length == 0,
                    "speech: a playable clip is cleaned up after playback");
            }
        });
    }

    [AvaloniaFact]
    public async Task ChromePersists()
    {
        WithTempHome(_ =>
        {
            var failuresSeen = new List<string>();
            var svc = new SettingsService(new AppSettings());
            var chrome = new ChromeViewModel(svc, status => failuresSeen.Add(status), () => { });

            chrome.ToggleThemeCommand.Execute(null);
            chrome.SelectBestTierCommand.Execute(null);
            chrome.ToggleSidebarCommand.Execute(null);

            var saved = SettingsService.Load();
            Assert.True(saved.Theme == ThemeMode.Light,
                "chrome: the theme toggle is saved to settings.json without a window close");
            Assert.True(saved.Tier == QualityTier.Best,
                "chrome: a tier switch is saved to settings.json without a window close");
            Assert.True(!saved.SidebarVisible && failuresSeen.Count == 0,
                "chrome: the sidebar toggle is saved and no save error was reported");

            // the tone pills and the gender combos go through the same one write path, so they are on
            // disk immediately as well, not only when the window closes
            chrome.SetFormalityCommand.Execute("1"); // the formal pill
            chrome.SetStyleCommand.Execute("2"); // the creative pill
            chrome.SpeakerIndex = (int)Gender.Female;
            chrome.AddresseeIndex = (int)Gender.Male;
            var saved2 = SettingsService.Load();
            Assert.True(saved2.Options.Formality == Formality.Formal
                  && saved2.Options.Style == Style.Creative
                  && saved2.Options.SpeakerGender == Gender.Female
                  && saved2.Options.AddresseeGender == Gender.Male
                  && failuresSeen.Count == 0,
                "chrome: a tone pill or gender change is saved to settings.json immediately, without a window close");
        });
        // hosted here so the fixture needs no extra entry point
        await StarFollowsFreshRun();
        await UpdateCheckOpensOnce();
    }

    /// <summary>The star follows a fresh run: after a row is picked in the list and a new translation
    /// lands, toggling favorite acts on the entry the panes show, so the icon and the action agree.</summary>
    static async Task StarFollowsFreshRun()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream)) body = await reader.ReadToEndAsync();
                if (body.Contains("\"stream\":true"))
                {
                    await WriteSse(ctx,
                        "data: {\"choices\":[{\"delta\":{\"content\":\"hallo\"}}]}\n\n",
                        "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}\n\n",
                        "data: [DONE]\n\n");
                }
                else
                {
                    ctx.Response.ContentType = "application/json";
                    var json = "{\"choices\":[{\"message\":{\"content\":\"\"}}],\"usage\":{\"prompt_tokens\":0,\"completion_tokens\":0}}";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                    ctx.Response.Close();
                }
            }
        });

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "en",
            TargetLang = "de",
            Transliteration = false,
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http);
        try
        {
            vm.InputText = "first text";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();
            var first = vm.History.Current;
            Assert.True(first is not null, "star target: the first run lands as the current entry");

            // clicking the row picks it in the list while the panes show it
            vm.History.SelectedEntry = first;
            vm.History.SetSelection([first]);

            vm.InputText = "second text";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();
            var second = vm.History.Current;
            Assert.True(second is not null && !ReferenceEquals(first, second),
                "star target: the second run becomes the current entry");

            vm.History.ToggleFavoriteCommand.Execute(null);
            Assert.True(second is { Favorite: true } && first is { Favorite: false }
                  && vm.History.FavoriteIcon == MaterialIconKind.Star,
                "star target: after a fresh run the star toggles the current entry, matching the icon it shows");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Two checks that find the same release open the update window once; the details button
    /// can still reopen it on demand.</summary>
    static async Task UpdateCheckOpensOnce()
    {
        var release = new UpdateResponse("9.9.9", "https://example.invalid/release", "");
        var about = new AboutViewModel(new AppMetadata { APILink = "https://example.invalid/api" },
            new StubUpdates(release), new AppSettings());
        var opened = 0;
        about.UpdateFound += _ => opened++;
        await about.CheckCommand.ExecuteAsync(null);
        await about.CheckCommand.ExecuteAsync(null);
        Assert.True(opened == 1 && about.HasUpdate,
            "update modal: a second check for the same release opens no additional window");
        about.ShowDetailsCommand.Execute(null);
        Assert.True(opened == 2, "update modal: the details button still reopens the window on demand");
    }

    [AvaloniaFact]
    public void SettingsWindowEnterOnButtonOrMultilineTextBoxDoesNotSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.invalid/v1", Model = "m" }],
            };
            var vm = new SettingsViewModel(new SettingsService(settings), new HttpClient());
            var closed = false;
            vm.CloseRequested += (_, _) => closed = true;
            var window = new SettingsWindow(vm, new History(dir));
            window.Show();
            try
            {
                var button = new Button { Content = "Test" };
                window.Content = button;
                button.Focus();
                button.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                Assert.False(closed);

                var multiLine = new TextBox { AcceptsReturn = true };
                window.Content = multiLine;
                multiLine.Focus();
                multiLine.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                Assert.False(closed);

                var singleLine = new TextBox { AcceptsReturn = false };
                window.Content = singleLine;
                singleLine.Focus();
                var singleLineEnter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
                singleLine.RaiseEvent(singleLineEnter);
                Assert.True(singleLineEnter.Handled);
                Assert.True(closed);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void SettingsWindowEnterInPresetNameInputAddsPresetWithoutSaving()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.invalid/v1", Model = "m" }],
            };
            var vm = new SettingsViewModel(new SettingsService(settings), new HttpClient());
            var closed = false;
            vm.CloseRequested += (_, _) => closed = true;
            var window = new SettingsWindow(vm, new History(dir));
            window.Show();
            try
            {
                vm.SettingsTab = 5;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var presetBox = window.FindControl<Hakata.Views.Settings.PresetsPage>("PresetsPageView")?
                    .FindControl<TextBox>("NewPresetNameBox");
                Assert.NotNull(presetBox);
                vm.Presets.NewPresetName = "Legal contract";
                presetBox.Focus();
                var enter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
                presetBox.RaiseEvent(enter);
                Assert.True(enter.Handled);
                Assert.False(closed);
                Assert.Contains(vm.Presets.Items, p => p.Name == "Legal contract");

                vm.SettingsTab = 8;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var profilesPage = window.FindControl<Hakata.Views.Settings.ProfilesPage>("ProfilesPageView");
                var newProfileBox = profilesPage?.FindControl<TextBox>("NewProfileNameBox");
                Assert.NotNull(newProfileBox);
                newProfileBox.Focus();
                var profileEnter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
                newProfileBox.RaiseEvent(profileEnter);
                Assert.True(profileEnter.Handled);
                Assert.False(closed);

                var renameProfileBox = profilesPage?.FindControl<TextBox>("RenameProfileNameBox");
                Assert.NotNull(renameProfileBox);
                renameProfileBox.Focus();
                var renameEnter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
                renameProfileBox.RaiseEvent(renameEnter);
                Assert.True(renameEnter.Handled);
                Assert.False(closed);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void PresetRestoreReappliesOptions()
    {
        var settings = new AppSettings();
        var gaming = new TranslationPreset { Name = "Gaming", Context = "in-game", Formality = Formality.Informal };
        settings.Options.Presets.Add(gaming);
        var applied = 0;
        var vm = new PresetsViewModel(new SettingsService(settings), () => applied++);

        vm.SelectedPreset = gaming;
        Assert.False(vm.IsModified);
        Assert.Equal(Formality.Informal, settings.Options.Formality);

        settings.Options.Formality = Formality.Formal;
        vm.NoteOptionsEdited();
        Assert.True(vm.IsModified);

        Assert.True(vm.RestorePresetCommand.CanExecute(null));
        vm.RestorePresetCommand.Execute(null);
        Assert.False(vm.IsModified);
        Assert.Equal(Formality.Informal, settings.Options.Formality);
        Assert.Equal(2, applied);
    }

    [Fact]
    public void SettingsNormalizeHandlesNullsAndExtremeNumbers()
    {
        var json = """
        {
          "SourceLang": null,
          "TargetLang": "",
          "BasicModel": null,
          "InputPricePerMTok": -5,
          "OutputPricePerMTok": 1e30,
          "SpeechPricePerMinute": 1e30,
          "SoundPricePerMChars": -1,
          "SoundCacheEntries": -10,
          "TransliterationMaxChars": -20,
          "FavoriteLanguages": [null, "  JA ", "auto", "url", "klingon", "ja", "EN_US"]
        }
        """;
        var settings = JsonSerializer.Deserialize<AppSettings>(json, AppJson.Options)!;
        SettingsService.Normalize(settings);

        Assert.Equal("auto", settings.SourceLang);
        Assert.Equal("en", settings.TargetLang);
        Assert.Equal(["ja", "en_us"], settings.FavoriteLanguages);

        var legacyUrl = new AppSettings { SourceLang = "url" };
        SettingsService.Normalize(legacyUrl);
        Assert.Equal("auto", legacyUrl.SourceLang);
        Assert.Equal("", settings.BasicModel);
        Assert.Equal(0, settings.InputPricePerMTok);
        Assert.True(settings.OutputPricePerMTok <= 1_000_000_000d);
        Assert.True(settings.SpeechPricePerMinute <= 1_000_000_000d);
        Assert.Equal(0, settings.SoundPricePerMChars);
        Assert.Equal(0, settings.SoundCacheEntries);
        Assert.Equal(0, settings.TransliterationMaxChars);

        var svc = new SettingsService(settings);
        var settingsVm = new SettingsViewModel(svc);
        var usageVm = new UsageViewModel(svc, new EmptyCatalog());
        Assert.True(settingsVm.SpeechPricePerMinute >= 0);
        Assert.True(usageVm.OutputPrice >= 0);
        usageVm.Dispose();
    }

    [Fact]
    public void GlossaryCrudAndPersistence()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var svc = new SettingsService(settings);
        var vm = new GlossaryViewModel(svc);

        vm.DraftSource = "  API key  ";
        vm.DraftKindIndex = 0;
        vm.DraftTarget = "  ключ API  ";
        vm.DraftFrom = GlossaryViewModel.LanguageChoices.First(l => l.Iso == "en");
        vm.DraftTo = GlossaryViewModel.LanguageChoices.First(l => l.Iso == "ru");
        Assert.True(vm.AddEntryCommand.CanExecute(null));
        vm.AddEntryCommand.Execute(null);

        Assert.Single(vm.Items);
        Assert.Single(settings.Options.Glossary);
        Assert.Equal("API key", vm.Items[0].Source);
        Assert.Equal("ключ API", vm.Items[0].Target);
        Assert.Equal("en", vm.Items[0].From);
        Assert.Equal("ru", vm.Items[0].To);

        vm.DraftSource = "Hakata";
        vm.DraftKindIndex = 1; // Do not translate
        vm.DraftFrom = GlossaryViewModel.LanguageChoices[0];
        vm.DraftTo = GlossaryViewModel.LanguageChoices[0];
        vm.DraftCaseSensitive = true;
        vm.AddEntryCommand.Execute(null);

        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(GlossaryRuleKind.DoNotTranslate, vm.Items[1].Kind);
        Assert.Equal("", vm.Items[1].Target);
        Assert.True(vm.Items[1].CaseSensitive);
        Assert.False(vm.DraftCaseSensitive);

        // Move up
        vm.SelectedEntry = vm.Items[1];
        Assert.True(vm.MoveUpCommand.CanExecute(null));
        vm.MoveUpCommand.Execute(null);
        Assert.Equal("Hakata", vm.Items[0].Source);

        // Update selected
        vm.DraftSource = "Hakata App";
        vm.UpdateEntryCommand.Execute(null);
        Assert.Equal("Hakata App", vm.Items[0].Source);

        // Export / MergeJson
        var json = vm.ToJson();
        var mergedSame = vm.MergeJson(json);
        Assert.Equal(0, mergedSame);

        var extraJson = """
            [
              {"Source":"token","Target":"токен","Kind":"translateAs","From":"auto","To":"ru","Enabled":true},
              {"Source":"","Target":"bad"},
              {"Source":"bad2","Target":"","Kind":"translateAs"}
            ]
            """;
        var mergedNew = vm.MergeJson(extraJson);
        Assert.Equal(1, mergedNew);
        Assert.Equal(3, vm.Items.Count);
        Assert.Equal("", vm.Items[2].From); // "auto" normalized to ""

        // Armed delete
        vm.SelectedEntry = vm.Items[0];
        vm.DeleteEntryCommand.Execute(null);
        Assert.True(vm.DeleteArmed);
        Assert.Equal(3, vm.Items.Count);
        vm.DeleteEntryCommand.Execute(null);
        Assert.False(vm.DeleteArmed);
        Assert.Equal(2, vm.Items.Count);

        // Normalize drops invalid entries
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "  ", Target = "x" });
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "x", Target = "  ", Kind = GlossaryRuleKind.TranslateAs });
        SettingsService.Normalize(settings);
        Assert.Equal(2, settings.Options.Glossary.Count);
    }

    /// <summary>EncryptPlaintextIfPresent must remain a no-op when settings.json is locked.</summary>
    [Fact]
    public void SettingsEncryptPlaintextHandlesLockedFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{}");
            var key = new byte[32];
            using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            SettingsService.EncryptPlaintextIfPresent(dir, key);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>GlossaryViewModel.Dispose unsubscribes from GlossaryEntry.PropertyChanged.</summary>
    [Fact]
    public void GlossaryViewModelDisposeUnsubscribes()
    {
        var settings = new AppSettings();
        var entry = new GlossaryEntry { Source = "API", Target = "API", Enabled = true };
        settings.Options.Glossary.Add(entry);
        var changes = 0;
        var vm = new GlossaryViewModel(new SettingsService(settings), glossaryChanged: () => changes++);
        entry.Enabled = false;
        Assert.Equal(1, changes);
        vm.Dispose();
        entry.Enabled = true;
        Assert.Equal(1, changes);
    }

    [Fact]
    public void GlossaryViewModelRejectsExactDuplicatesAndSupportsClearDraft()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var reported = "";
        using var vm = new GlossaryViewModel(new SettingsService(settings), report: m => reported = m);

        vm.DraftSource = "Hakata";
        vm.DraftTarget = "博多";
        vm.AddEntryCommand.Execute(null);
        Assert.Single(vm.Items);
        Assert.Equal("", reported);

        // Exact duplicate is rejected
        vm.DraftSource = "Hakata";
        vm.DraftTarget = "博多";
        vm.AddEntryCommand.Execute(null);
        Assert.Single(vm.Items);
        Assert.False(string.IsNullOrEmpty(reported));

        // ClearDraft deselects and wipes draft fields
        vm.SelectedEntry = vm.Items[0];
        Assert.True(vm.HasEntry);
        vm.ClearDraftCommand.Execute(null);
        Assert.False(vm.HasEntry);
        Assert.Equal("", vm.DraftSource);
        Assert.Equal("", vm.DraftTarget);
    }

    [Fact]
    public void PresetsViewModelRejectsDuplicateOnAddAndAvoidsMixedContextInManageOnly()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Options =
            {
                Context = "live-default-context",
                Formality = Formality.Formal,
                Presets = [new TranslationPreset { Name = "Existing", Context = "selected-preset-context", Formality = Formality.Informal }],
            },
        };
        var reported = "";
        var vm = new PresetsViewModel(new SettingsService(settings), report: m => reported = m, manageOnly: true);

        // Duplicate name is rejected instead of silently overwriting
        vm.SelectedPreset = vm.Items[0];
        vm.NewPresetName = "existing";
        vm.AddPresetCommand.Execute(null);
        Assert.Single(vm.Items);
        Assert.Equal("selected-preset-context", vm.Items[0].Context);
        Assert.False(string.IsNullOrEmpty(reported));

        // Creating a new preset in manageOnly mode uses settings.Options.Context (not SelectedPreset.Context)
        vm.NewPresetName = "Fresh";
        vm.AddPresetCommand.Execute(null);
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal("live-default-context", vm.Items[1].Context);
        Assert.Equal(Formality.Formal, vm.Items[1].Formality);
    }

    [Fact]
    public void SettingsViewModelRevertingChangesClearsDirty()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig
                {
                    Name = "OpenAI",
                    BaseUrl = "https://api.example.com/v1",
                    Model = "gpt-4o",
                    ExtraModels = ["gpt-4o-mini"],
                }
            ],
            BasicProvider = "OpenAI",
            BasicModel = "gpt-4o",
            Temperature = 0.2,
            MaxTokens = 0,
            ShowTrayIcon = true,
            CheckUpdatesOnLaunch = true,
        };

        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        Assert.False(vm.IsDirty);
        Assert.Equal("Save  Enter", vm.SaveText);

        // 1. Scalar edit and revert
        vm.Temperature = 0.6m;
        Assert.True(vm.IsDirty);
        Assert.Equal("Save (unsaved changes)  Enter", vm.SaveText);
        vm.Temperature = 0.2m;
        Assert.False(vm.IsDirty);
        Assert.Equal("Save  Enter", vm.SaveText);

        // 2. Toggle LimitMaxTokens on (auto-fills MaxTokens = 4096) and back off
        vm.LimitMaxTokens = true;
        Assert.True(vm.IsDirty);
        vm.LimitMaxTokens = false;
        Assert.False(vm.IsDirty);

        // 3. Slot and About edits and reverts
        vm.Slots.BasicModel = "gpt-4o-mini";
        Assert.True(vm.IsDirty);
        vm.Slots.BasicModel = "gpt-4o";
        Assert.False(vm.IsDirty);

        vm.About.AutoCheck = false;
        Assert.True(vm.IsDirty);
        vm.About.AutoCheck = true;
        Assert.False(vm.IsDirty);

        // 4. Custom header add and remove
        vm.AddCustomHeaderCommand.Execute(null);
        Assert.True(vm.IsDirty);
        vm.CustomHeaders[0].RemoveCommand.Execute(null);
        Assert.False(vm.IsDirty);

        // 5. Provider rename (cascades to Slots.BasicProvider) and rename back
        vm.Providers.Rows[0].Name = "Renamed";
        Assert.True(vm.IsDirty);
        vm.Providers.Rows[0].Name = "OpenAI";
        Assert.False(vm.IsDirty);

        // 6. Extra model edit and revert
        vm.Providers.Rows[0].ExtraModels[0].Id = "gpt-4.1";
        Assert.True(vm.IsDirty);
        vm.Providers.Rows[0].ExtraModels[0].Id = "gpt-4o-mini";
        Assert.False(vm.IsDirty);

        // 7. Save updates the baseline memento
        vm.ShowTrayIcon = false;
        Assert.True(vm.IsDirty);
        vm.SaveCommand.Execute(null);
        Assert.False(vm.IsDirty);

        vm.ShowTrayIcon = true;
        Assert.True(vm.IsDirty);
        vm.ShowTrayIcon = false;
        Assert.False(vm.IsDirty);
    }

    [AvaloniaFact]
    public void SettingsSearchBoxFiltersAndJumpsWithHighlightAndExpandsDisclosure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.invalid/v1", Model = "m" }],
            };
            var vm = new SettingsViewModel(new SettingsService(settings), new HttpClient());
            var closed = false;
            vm.CloseRequested += (_, _) => closed = true;
            var window = new SettingsWindow(vm, new History(dir));
            window.Show();
            try
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var tabs = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window)
                    .OfType<TabControl>().First();
                var searchBox = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBox>().First(b => b.Name == "PART_SearchBox");
                var resultsList = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<ListBox>().First(l => l.Name == "PART_SearchResults");
                var navPresenter = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<Avalonia.Controls.Presenters.ItemsPresenter>().First(p => p.Name == "PART_ItemsPresenter");

                // Ctrl+F focuses the rail search box
                window.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.F,
                    KeyModifiers = ShortcutPlatform.PrimaryModifier,
                });
                Assert.True(searchBox.IsFocused);
                Assert.False(vm.ModelsAdvancedExpanded);

                // Typing a query switches the rail to matching settings
                searchBox.Text = "Exact temperature";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.False(navPresenter.IsVisible);
                Assert.True(resultsList.IsVisible);
                Assert.True(resultsList.ItemCount >= 1);
                var top = Assert.IsType<Hakata.Views.Settings.SettingsSearchEntry>(resultsList.SelectedItem);
                Assert.Equal("Exact temperature", top.Title);
                Assert.Equal(1, top.TabIndex);

                // Enter jumps to the tab, expands collapsed DisclosureToggle, highlights row, and does NOT save/close
                var enter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
                searchBox.RaiseEvent(enter);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.True(enter.Handled);
                Assert.False(closed);
                Assert.Equal(1, vm.SettingsTab);
                Assert.True(vm.ModelsAdvancedExpanded);
                Assert.Contains("searchMatch", top.Target.Classes);

                // First Escape clears search without closing the window
                var esc1 = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
                searchBox.RaiseEvent(esc1);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.True(esc1.Handled);
                Assert.False(closed);
                Assert.Equal("", searchBox.Text);
                Assert.True(navPresenter.IsVisible);
                Assert.False(resultsList.IsVisible);

                // Second Escape (with empty search) cancels/closes the dialog
                var esc2 = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
                window.RaiseEvent(esc2);
                Assert.True(esc2.Handled);
                Assert.True(closed);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [AvaloniaFact]
    public void SettingsSearchRespectsFirstRunHiddenTabsAndNoResultsState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var vm = new SettingsViewModel(new SettingsService(new AppSettings()), new HttpClient());
            Assert.True(vm.IsFirstRun);
            var window = new SettingsWindow(vm, new History(dir));
            window.Show();
            try
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var tabs = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window)
                    .OfType<TabControl>().First();
                var searchBox = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBox>().First(b => b.Name == "PART_SearchBox");
                var resultsList = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<ListBox>().First(l => l.Name == "PART_SearchResults");
                var noResults = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBlock>().First(t => t.Name == "PART_NoResults");

                // About tab is hidden on first run, so its rows must not appear in search results
                searchBox.Text = "Check for updates at launch";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.False(resultsList.IsVisible);
                Assert.True(noResults.IsVisible);
                Assert.Equal(0, resultsList.ItemCount);

                // Visible tab setting still resolves
                searchBox.Text = "Show transliteration";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.True(resultsList.IsVisible);
                Assert.False(noResults.IsVisible);
                var match = Assert.IsType<Hakata.Views.Settings.SettingsSearchEntry>(resultsList.SelectedItem);
                Assert.Equal("Show transliteration", match.Title);
                Assert.Equal(3, match.TabIndex);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    sealed class StubUpdates(UpdateResponse? result) : IUpdateService
    {
        public Task<UpdateResponse?> CheckForUpdates() => Task.FromResult(result);
    }

    sealed class BlockingCatalog(TaskCompletionSource<List<ModelListing>> result, Action<CancellationToken> onCall) : IModelCatalog
    {
        public Task<List<ModelListing>> ListModelCatalogAsync(ProviderRoute route, CancellationToken ct = default)
        {
            onCall(ct);
            return result.Task;
        }
    }

    [Fact]
    public async Task NormalizationCaseInsensitivityRouteRulesReleaseNotesAndCleanup()
    {
        // 1. SettingsNormalizer: trims Preset.Name, drops undefined GlossaryEntry.Kind with empty Target, case-insensitive "auto"
        var settings = new AppSettings { PersistenceDisabled = true };
        settings.Options.Presets.Add(new TranslationPreset { Name = "  Spaced  ", Context = "ctx" });
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "bad", Target = "", Kind = (GlossaryRuleKind)99 });
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "ok", Target = "ok-t", From = "AUTO", To = "  AuTo " });
        SettingsNormalizer.Normalize(settings);
        Assert.Equal("Spaced", settings.Options.Presets[0].Name);
        Assert.Single(settings.Options.Glossary);
        Assert.Equal("ok", settings.Options.Glossary[0].Source);
        Assert.Equal("", settings.Options.Glossary[0].From);
        Assert.Equal("", settings.Options.Glossary[0].To);

        // 2. GlossaryTransfer & PresetTransfer: trim whitespace IDs, normalize "AUTO", trim existing preset names
        var importedGlossary = GlossaryTransfer.ParseNewEntries(
            """[{"Id":"   ","Source":"term","Target":"t","From":"AUTO","To":"Auto"}]""",
            []);
        Assert.Single(importedGlossary);
        Assert.False(string.IsNullOrWhiteSpace(importedGlossary[0].Id));
        Assert.Equal("", importedGlossary[0].From);
        Assert.Equal("", importedGlossary[0].To);

        var importedPresets = PresetTransfer.ParseNewEntries(
            """[{"Id":"   ","Name":"Formal"},{"Id":"  ","Name":"Fresh"}]""",
            [new TranslationPreset { Id = "p1", Name = "  Formal  " }]);
        Assert.Single(importedPresets);
        Assert.Equal("Fresh", importedPresets[0].Name);
        Assert.False(string.IsNullOrWhiteSpace(importedPresets[0].Id));

        // 3. Languages.NameOf & LanguageCatalog.Build: case-insensitive ISO lookup and counting
        Assert.Equal("English", Languages.NameOf("EN"));
        Assert.Equal("Chinese (Traditional)", Languages.NameOf(" zh_TW "));
        var catalogList = LanguageCatalog.Build(
            [
                new HistoryEntry { From = "AUTO", To = "FR" },
                new HistoryEntry { From = "FR", To = "EN" },
            ],
            includeAuto: false);
        Assert.Equal("fr", catalogList[0].Iso);

        // 4. SettingsViewModel: BuildLanguageRouteRules preserves disabled rules alongside enabled ones; OnProvidersChanged notifies hints
        var svm = new SettingsViewModel(new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p1", BaseUrl = "https://one.example/v1", Model = "m1" }],
        }));
        var langJa = svm.RouteRuleSourceLanguages.First(l => l.Iso == "ja");
        var langEn = svm.RouteRuleLanguages.First(l => l.Iso == "en");
        var langDe = svm.RouteRuleLanguages.First(l => l.Iso == "de");
        svm.LanguageRouteRules.Add(new SettingsViewModel.LanguageRouteRuleRow(svm, langJa, langEn, enabled: false));
        svm.LanguageRouteRules.Add(new SettingsViewModel.LanguageRouteRuleRow(svm, langJa, langDe, enabled: true));
        var builtRules = svm.BuildLanguageRouteRules();
        Assert.Equal(2, builtRules.Count);
        Assert.Contains(builtRules, r => !r.Enabled && r.TargetIso == "en");
        Assert.Contains(builtRules, r => r.Enabled && r.TargetIso == "de");

        var changedProps = new List<string>();
        svm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changedProps.Add(e.PropertyName); };
        svm.OnProvidersChanged();
        Assert.Contains(nameof(SettingsViewModel.SpeechUrlHint), changedProps);
        Assert.Contains(nameof(SettingsViewModel.SoundUrlHint), changedProps);
        svm.Dispose();

        // 5. ReleaseNotesFormatter: HTML-decodes image alt text and renders mailto autolinks as non-clickable text
        var blocks = ReleaseNotesFormatter.Parse("![Tom &amp; Jerry](https://example.com/a.png) <mailto:a@b.com> <https://example.com>");
        var runs = blocks.SelectMany(b => b.Runs).ToList();
        Assert.Contains(runs, r => r.Text == "Tom & Jerry" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "mailto:a@b.com" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "https://example.com" && r.Url == "https://example.com");

        // 6. History clears stale SaveNotice after a subsequent save succeeds
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var blocker = Path.Combine(dir, "history.db");
            Directory.CreateDirectory(blocker);
            using var history = new History(dir);
            history.Add(new HistoryEntry { From = "en", To = "de", Source = "a", Output = "b" });
            Assert.NotNull(history.SaveNotice);
            Directory.Delete(blocker);
            history.Save();
            Assert.Null(history.SaveNotice);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        // 7. UsageViewModel.Dispose cancels in-flight auto-price fetch and does not write prices afterwards
        var tcs = new TaskCompletionSource<List<ModelListing>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedCt = default;
        var priceSettings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m1" }],
        };
        var priceSvc = new SettingsService(priceSettings);
        var uvm = new UsageViewModel(priceSvc, new BlockingCatalog(tcs, ct => capturedCt = ct));
        uvm.Dispose();
        Assert.True(capturedCt.IsCancellationRequested);
        tcs.TrySetResult([new ModelListing("m1", 2.5, 5.0)]);
        await Task.Delay(30, TestContext.Current.CancellationToken);
        var (inPrice, outPrice) = priceSettings.PricesFor(priceSettings.Route(QualityTier.Standard));
        Assert.Equal(0, inPrice);
        Assert.Equal(0, outPrice);
    }

    sealed class RecordingLanguageApplier : ILanguageApplier
    {
        public List<string> Applied { get; } = [];
        public void Apply(string? code) => Applied.Add(code ?? "");
    }

    sealed class RowTestSequenceHandler(
        TaskCompletionSource firstStarted,
        TaskCompletionSource releaseFirst,
        Action<CancellationToken> onFirstToken) : HttpMessageHandler
    {
        int chatCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/audio/models", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            var call = Interlocked.Increment(ref chatCalls);
            if (call == 1)
            {
                onFirstToken(cancellationToken);
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"stale-model"}]}""", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"fresh-model"}]}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task SettingsValidatorProvidersRowTestModelMenuFallbackAndCancelLanguageDefer()
    {
        // 1. SettingsValidator rejects unnamed default provider with empty model when slot inherits default.
        var validationError = SettingsValidator.Validate(
            [new ProviderConfig { Name = "Primary", BaseUrl = "https://api.example.com/v1", Model = "" }],
            [("Standard", "", "")],
            speechUrl: "",
            soundUrl: "",
            proxyUrl: "",
            customHeaders: []);
        Assert.NotNull(validationError);

        // 2. ProvidersViewModel.TestSingleRow cancels superseded probe and preserves audio catalog on audio error.
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstCt = default;
        using var http = new HttpClient(new RowTestSequenceHandler(firstStarted, releaseFirst, ct => firstCt = ct));
        var svc = new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m0" }],
        });
        using var svm = new SettingsViewModel(svc, http);
        var row = svm.Providers.Rows[0];
        row.SpeechCatalog = [new ModelListing("existing-stt", null, null)];
        row.SoundCatalog = [new ModelListing("existing-tts", null, null)];

        svm.Providers.TestSingleRow(row);
        await firstStarted.Task;
        svm.Providers.TestSingleRow(row); // supersedes first test
        Assert.True(firstCt.IsCancellationRequested);
        releaseFirst.TrySetResult();
        for (var i = 0; i < 60 && (row.IsTesting || !row.Models.Contains("fresh-model")); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.Equal(["fresh-model"], row.Models);
        Assert.Single(row.SpeechCatalog);
        Assert.Equal("existing-stt", row.SpeechCatalog[0].Id);
        Assert.Single(row.SoundCatalog);
        Assert.Equal("existing-tts", row.SoundCatalog[0].Id);

        // 3. ModelMenuViewModel lists models across all providers and switches via session override without mutating saved tier settings.
        var multiSettings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "p1", BaseUrl = "https://p1.example.com/v1", Model = "m1", ExtraModels = ["m2"] },
                new ProviderConfig { Name = "p2", BaseUrl = "https://p2.example.com/v1", Model = "m3" },
            ],
            StandardProvider = "p1",
            StandardModel = "m1",
        };
        var multiSvc = new SettingsService(multiSettings);
        var menuStatus = "";
        var menu = new ModelMenuViewModel(multiSvc, () => QualityTier.Standard, s => menuStatus = s, () => { });
        await menu.LoadModelMenuAsync();
        Assert.Equal(3, menu.ModelChoices.Count);
        Assert.Contains(menu.ModelChoices, c => c.Provider == "p2" && c.Id == "m3");
        menu.PickModel(menu.ModelChoices.Single(c => c.Provider == "p2" && c.Id == "m3"));
        Assert.True(menu.HasOverride);
        Assert.Equal("p2", menu.ActiveRoute.Provider);
        Assert.Equal("m3", menu.ActiveRoute.Model);
        Assert.Equal("p1", multiSettings.StandardProvider);
        Assert.Equal("m1", multiSettings.StandardModel);
        Assert.True(menu.ModelChoices.Single(c => c.Provider == "p2" && c.Id == "m3").IsCurrent);
        Assert.False(menu.ModelChoices.Single(c => c.Provider == "p1" && c.Id == "m1").IsCurrent);
        Assert.False(string.IsNullOrEmpty(menuStatus));
        Assert.True(menu.ClearOverride());
        Assert.False(menu.HasOverride);
        Assert.Equal("p1", menu.ActiveRoute.Provider);
        Assert.Equal("m1", menu.ActiveRoute.Model);

        // 4. SettingsViewModel.Cancel defers language revert when CloseRequested has a host subscriber,
        //    and reverts immediately when unhosted.
        var applierHosted = new RecordingLanguageApplier();
        using (var hostedVm = new SettingsViewModel(new SettingsService(new AppSettings { PersistenceDisabled = true, UiLanguage = "en" }),
            http, languageApplier: applierHosted))
        {
            hostedVm.CloseRequested += (_, _) => { };
            hostedVm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "ru");
            applierHosted.Applied.Clear();
            hostedVm.CancelCommand.Execute(null);
            Assert.Empty(applierHosted.Applied);
        }
        Assert.Equal(["en"], applierHosted.Applied);

        var applierUnhosted = new RecordingLanguageApplier();
        using var unhostedVm = new SettingsViewModel(new SettingsService(new AppSettings { PersistenceDisabled = true, UiLanguage = "en" }),
            http, languageApplier: applierUnhosted);
        unhostedVm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "ru");
        applierUnhosted.Applied.Clear();
        unhostedVm.CancelCommand.Execute(null);
        Assert.Equal(["en"], applierUnhosted.Applied);
    }

    [AvaloniaFact]
    public void RouteRuleAnyOtherLanguageWildcardHasLocalizedDisplayName()
    {
        using var http = new HttpClient();
        var svc = new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
        });
        using var vm = new SettingsViewModel(svc, http);

        var wildcard = vm.RouteRuleSourceLanguages[0];
        Assert.Equal(AppSettings.AnyOtherLanguageIso, wildcard.Iso);
        Assert.False(string.IsNullOrWhiteSpace(wildcard.DisplayName));
        Assert.Equal(Loc.T("Settings_Translation_AnyOtherLanguage"), wildcard.DisplayName);
    }

    [Fact]
    public void SettingsValidatorDetailedReturnsOffendingTabIndex()
    {
        var validProvider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", Model = "m" };

        var noProvider = SettingsValidator.ValidateDetailed([], [], null, null, null, []);
        Assert.NotNull(noProvider);
        Assert.Equal(ProviderErrors.ProvidersTab, noProvider.TabIndex);

        var badSpeech = SettingsValidator.ValidateDetailed([validProvider], [], "not-a-url", null, null, []);
        Assert.NotNull(badSpeech);
        Assert.Equal(ProviderErrors.SpeechTab, badSpeech.TabIndex);

        var missingModel = SettingsValidator.ValidateDetailed(
            [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", Model = "" }],
            [("Basic", null, null, ProviderErrors.ModelsTab)],
            null, null, null, []);
        Assert.NotNull(missingModel);
        Assert.Equal(ProviderErrors.ModelsTab, missingModel.TabIndex);

        var badHotkey = SettingsValidator.ValidateDetailed(
            [validProvider], [], null, null, null, [],
            globalHotkeyEnabled: true, globalHotkey: "NotAKey");
        Assert.NotNull(badHotkey);
        Assert.Equal(SettingsValidator.QuickTranslateTab, badHotkey.TabIndex);
    }

    sealed class RecordingThemeApplier : IThemeApplier
    {
        public List<ThemeMode> Applied { get; } = [];
        public void Apply(ThemeMode mode) => Applied.Add(mode);
    }

    [Fact]
    public void SettingsPerRowKeyRevealLiveThemePreviewAndNullNumeric()
    {
        var settings = new AppSettings
        {
            Theme = ThemeMode.Light,
            Providers =
            [
                new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", ApiKey = "k1", Model = "m1" },
                new ProviderConfig { Name = "B", BaseUrl = "https://b.example/v1", ApiKey = "k2", Model = "m2" },
            ],
        };
        var theme = new RecordingThemeApplier();
        using var client = new HttpClient();
        var vm = new SettingsViewModel(new SettingsService(settings), client, themeApplier: theme);

        // Per-row key reveal is independent.
        vm.Providers.Rows[0].ToggleKeyCommand.Execute(null);
        Assert.True(vm.Providers.Rows[0].KeyRevealed);
        Assert.False(vm.Providers.Rows[1].KeyRevealed);

        // Live theme preview applies immediately and reverts on Dispose before Save.
        vm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.Dark);
        Assert.Contains(ThemeMode.Dark, theme.Applied);
        vm.Dispose();
        Assert.Equal(ThemeMode.Light, theme.Applied[^1]);

        // Re-create for catalog error preservation and nullable NumericUpDown save checks.
        using var vm2 = new SettingsViewModel(new SettingsService(settings), client, themeApplier: theme);
        vm2.Say("Validation failed", error: true);
        vm2.OnCatalogsLoaded();
        Assert.True(vm2.IsError);
        Assert.Equal("Validation failed", vm2.Error);

        vm2.SpeechPricePerMinute = null;
        vm2.SoundPricePerMChars = null;
        vm2.SoundCacheEntries = null;
        vm2.TransliterationMaxChars = null;
        vm2.SidebarWidth = null;
        vm2.AlternativesCount = null;
        vm2.Temperature = null;
        vm2.MaxTokens = null;
        vm2.ChunkThreshold = null;
        vm2.LocalChunkThreshold = null;
        vm2.SaveCommand.Execute(null);
        Assert.Equal(0, settings.SpeechPricePerMinute);
        Assert.Equal(20, settings.SoundCacheEntries);
        Assert.Equal(3, settings.Options.AlternativesCount);
    }

    [Fact]
    public void SettingsLocalEndpointDefaultModelRefreshCleanBaselineAndDisabledDuplicateRules()
    {
        // Local endpoint (e.g. LM Studio) with blank default model must still allow saving Settings.
        var localErr = SettingsValidator.ValidateDetailed(
            [new ProviderConfig { Name = "LM Studio", BaseUrl = "http://localhost:1234/v1", Model = "" }],
            [("Basic", null, null, ProviderErrors.ModelsTab)],
            null, null, null, []);
        Assert.Null(localErr);

        // OnCatalogsLoaded(preserveCleanBaseline: true) must reset IsDirty back to false after rebasing baseline.
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "" }],
        };
        using var client = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), client);
        Assert.False(vm.IsDirty);
        vm.Providers.Rows[0].Model = "auto-picked";
        Assert.True(vm.IsDirty);
        vm.OnCatalogsLoaded(preserveCleanBaseline: true);
        Assert.False(vm.IsDirty);

        // Disabled duplicate LanguageRouteRule must not block Save when only one rule for that source is enabled.
        vm.AddLanguageRouteRuleCommand.Execute(null);
        vm.AddLanguageRouteRuleCommand.Execute(null);
        vm.LanguageRouteRules[1].Source = vm.LanguageRouteRules[0].Source;
        vm.LanguageRouteRules[1].Enabled = false;
        vm.SaveCommand.Execute(null);
        Assert.Equal("", vm.Error);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public void PresetsUpdateSavesModifiedToneOptionsInPlacePreservingId()
    {
        var preset = new TranslationPreset
        {
            Id = "preset-keep-id",
            Name = "Work",
            Context = "emails",
            Formality = Formality.Formal,
            Complexity = Complexity.Standard,
            Style = Style.Natural,
        };
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Options = new TranslationOptions
            {
                Presets = [preset],
            },
        };
        var reported = "";
        var committed = 0;
        var vm = new PresetsViewModel(new SettingsService(settings), report: m => reported = m);
        vm.PresetCommitted += () => committed++;
        vm.SelectedPreset = preset;
        Assert.False(vm.IsModified);
        Assert.False(vm.UpdatePresetCommand.CanExecute(null));

        settings.Options.Formality = Formality.Informal;
        settings.Options.Style = Style.Literal;
        vm.NoteOptionsEdited();
        Assert.True(vm.IsModified);
        Assert.True(vm.UpdatePresetCommand.CanExecute(null));

        vm.UpdatePresetCommand.Execute(null);
        Assert.False(vm.IsModified);
        Assert.False(vm.UpdatePresetCommand.CanExecute(null));
        Assert.Single(vm.Items);
        Assert.Equal("preset-keep-id", preset.Id);
        Assert.Equal(Formality.Informal, preset.Formality);
        Assert.Equal(Style.Literal, preset.Style);
        Assert.Equal("emails", preset.Context);
        Assert.Equal(1, committed);
        Assert.Contains("Work", reported);
    }

    [Fact]
    public void SpeechVoiceResolverPreservesCustomVoiceWhenCatalogHasNoVoicesForModel()
    {
        var catalog = new[]
        {
            new ModelListing("tts-listed", null, null, null, null, ["alloy", "nova"], "alloy"),
            new ModelListing("tts-no-voices", null, null),
        };
        var fallback = new[] { "alloy", "nova" };

        // Custom model not present in a non-empty TTS catalog: saved custom voice must NOT be wiped on load.
        var customModel = SpeechVoiceResolver.Resolve(
            catalog, "custom-tts-v2", "marin", modelChanged: false, loading: true, fallback, providerChanged: false);
        Assert.Null(customModel.NextVoice);

        // Listed model without declared voices/default: saved custom voice must NOT be wiped on load.
        var voicelessModel = SpeechVoiceResolver.Resolve(
            catalog, "tts-no-voices", "marin", modelChanged: false, loading: true, fallback, providerChanged: false);
        Assert.Null(voicelessModel.NextVoice);

        // Switching to a different sound provider still clears an incompatible voice.
        var switchedProvider = SpeechVoiceResolver.Resolve(
            catalog, "tts-no-voices", "marin", modelChanged: false, loading: false, fallback, providerChanged: true);
        Assert.Equal("", switchedProvider.NextVoice);

        // Listed model WITH declared voices still replaces an invalid saved voice with its default.
        var invalidForListed = SpeechVoiceResolver.Resolve(
            catalog, "tts-listed", "marin", modelChanged: false, loading: true, fallback, providerChanged: false);
        Assert.Equal("alloy", invalidForListed.NextVoice);
    }

    [Fact]
    public void BuildLanguageRouteRulesPreservesDisabledDuplicateAlongsideEnabledRule()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
        };
        using var client = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), client);

        vm.AddLanguageRouteRuleCommand.Execute(null);
        vm.AddLanguageRouteRuleCommand.Execute(null);
        var ja = vm.RouteRuleSourceLanguages.First(l => l.Iso == "ja");
        var en = vm.RouteRuleLanguages.First(l => l.Iso == "en");
        var de = vm.RouteRuleLanguages.First(l => l.Iso == "de");

        vm.LanguageRouteRules[0].Source = ja;
        vm.LanguageRouteRules[0].Target = en;
        vm.LanguageRouteRules[0].Enabled = false;
        vm.LanguageRouteRules[1].Source = ja;
        vm.LanguageRouteRules[1].Target = de;
        vm.LanguageRouteRules[1].Enabled = true;

        vm.SaveCommand.Execute(null);
        Assert.Equal("", vm.Error);
        Assert.Equal(2, settings.LanguageRouteRules.Count);
        Assert.Contains(settings.LanguageRouteRules, r => r.SourceIso == "ja" && r.TargetIso == "en" && !r.Enabled);
        Assert.Contains(settings.LanguageRouteRules, r => r.SourceIso == "ja" && r.TargetIso == "de" && r.Enabled);
        Assert.Equal("de", settings.ResolveLanguageRouteRule("ja", isQuickTranslate: false));
    }

    [Fact]
    public void UpdatePresetPreservesSaveErrorWhenDiskWriteFails() => WithTempHome(dir =>
    {
        Directory.CreateDirectory(Path.Combine(dir, "settings.json"));
        var preset = new TranslationPreset { Id = "p1", Name = "Work", Formality = Formality.Formal };
        var settings = new AppSettings { Options = new TranslationOptions { Presets = [preset] } };
        var reported = "";
        var vm = new PresetsViewModel(new SettingsService(settings), report: m => reported = m);
        vm.SelectedPreset = preset;
        settings.Options.Formality = Formality.Informal;
        vm.NoteOptionsEdited();

        vm.UpdatePresetCommand.Execute(null);
        Assert.Contains(Loc.T("SettingsVM_Presets_SaveFailedPrefix"), reported);
        Assert.DoesNotContain(Loc.T("VM_Preset_Updated", "Work"), reported);
    });

    /// <summary>BUG-03: External TryMutate for QuickTranslateTargetLang syncs into open SettingsViewModel without losing local edits or falsely marking dirty, and Save does not overwrite them.</summary>
    [Fact]
    public void ExternalSettingsSaveSyncsQuickTargetIntoOpenSettingsVm() => WithTempHome(_ =>
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = false,
            Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
            QuickTranslateTargetLang = "de",
            Temperature = 0.2,
        };
        var svc = new SettingsService(settings);
        using var client = new HttpClient();
        using var vm = new SettingsViewModel(svc, client);
        Assert.False(vm.IsDirty);

        // 1. Clean open dialog syncs external TryMutate without marking dirty
        svc.TryMutate(s =>
        {
            s.QuickTranslateTargetLang = "fr";
        }, "save failed", null);
        Assert.Equal("fr", vm.SelectedQuickTargetLang.Iso);
        Assert.False(vm.IsDirty);

        // 2. User edits an unrelated field while external TryMutate changes QuickTranslateTargetLang again:
        //    the unrelated edit is preserved, external changes sync in, and Save keeps the external values.
        vm.Temperature = 0.6m;
        Assert.True(vm.IsDirty);

        svc.TryMutate(s =>
        {
            s.QuickTranslateTargetLang = "ja";
        }, "save failed", null);
        Assert.Equal("ja", vm.SelectedQuickTargetLang.Iso);
        Assert.Equal(0.6m, vm.Temperature);
        Assert.True(vm.IsDirty);

        vm.SaveCommand.Execute(null);
        Assert.Equal("", vm.Error);
        Assert.Equal("ja", settings.QuickTranslateTargetLang);
        Assert.Equal(0.6, settings.Temperature);
    });

    /// <summary>BUG-19: SettingsValidator.ValidateDetailed rejects a missing QuickTranslateProvider on QuickTranslateTab even when QuickTranslateModel is non-empty, while keeping ModelsTab stale-provider drop intact.</summary>
    [Fact]
    public void ValidateDetailedRejectsMissingQuickProviderEvenWithModel_WhileModelsTabAllowsStaleProviderDrop()
    {
        IReadOnlyList<ProviderConfig> providers =
        [
            new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
        ];

        var quickErr = SettingsValidator.ValidateDetailed(
            providers,
            [(Loc.T("Validation_SlotQuickTranslate"), "RemovedProvider", "gpt-4o-mini", SettingsValidator.QuickTranslateTab)],
            speechUrl: "",
            soundUrl: "",
            proxyUrl: "",
            customHeaders: []);
        Assert.NotNull(quickErr);
        Assert.Equal(SettingsValidator.QuickTranslateTab, quickErr!.TabIndex);
        Assert.Contains("RemovedProvider", quickErr.Message);

        var modelsOk = SettingsValidator.ValidateDetailed(
            providers,
            [(Loc.T("Validation_SlotStandard"), "RemovedProvider", "gpt-4o-mini", ProviderErrors.ModelsTab)],
            speechUrl: "",
            soundUrl: "",
            proxyUrl: "",
            customHeaders: []);
        Assert.Null(modelsOk);
    }

    [Fact]
    public void SettingsAppearanceRollbackTracksLanguagePreviewSaveAndTransitionSuppression() => WithTempHome(_ =>
    {
        var theme = new RecordingThemeApplier();
        var lang = new RecordingLanguageApplier();
        using var http = new HttpClient();

        // 1. Saved changes clear preview flags so subsequent Dispose does not re-apply appearance.
        var savedSettings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            Theme = ThemeMode.Light,
            UiLanguage = "en",
        };
        var savedVm = new SettingsViewModel(new SettingsService(savedSettings), http, themeApplier: theme, languageApplier: lang);
        savedVm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.Dark);
        savedVm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "ja");
        savedVm.SaveCommand.Execute(null);
        theme.Applied.Clear();
        lang.Applied.Clear();
        savedVm.Dispose();
        Assert.Empty(theme.Applied);
        Assert.Empty(lang.Applied);

        // 2. SuppressRollbackOnDispose skips reverting previewed theme and language on Dispose.
        var transitionSettings = new AppSettings
        {
            PersistenceDisabled = true,
            Theme = ThemeMode.Light,
            UiLanguage = "en",
        };
        var transitionVm = new SettingsViewModel(new SettingsService(transitionSettings), http, themeApplier: theme, languageApplier: lang);
        transitionVm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.Dark);
        transitionVm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "ja");
        theme.Applied.Clear();
        lang.Applied.Clear();
        transitionVm.SuppressRollbackOnDispose();
        transitionVm.Dispose();
        Assert.Empty(theme.Applied);
        Assert.Empty(lang.Applied);
        Assert.Equal(ThemeMode.Light, transitionSettings.Theme);
        Assert.Equal("en", transitionSettings.UiLanguage);
    });

    [Fact]
    public void DeletingPresetClearsDanglingReferencesWithoutMarkingSettingsDirty() => WithTempHome(_ =>
    {
        var p1 = new TranslationPreset { Id = "p1", Name = "First" };
        var p2 = new TranslationPreset { Id = "p2", Name = "Second" };
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            Options = new TranslationOptions
            {
                Presets = [p1, p2],
                Preset = "p2",
            },
            QuickTranslatePresetId = "p2",
        };
        var svc = new SettingsService(settings);
        svc.Save();
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(svc, http);

        Assert.False(vm.IsDirty);
        Assert.Equal("p2", vm.SelectedQuickPreset.Id);

        // Delete p2 in manage-only Presets tab: clears both preset references on disk and keeps IsDirty false.
        vm.Presets.SelectedPreset = p2;
        vm.Presets.DeletePresetCommand.Execute(null);
        vm.Presets.DeletePresetCommand.Execute(null);

        Assert.False(vm.IsDirty);
        Assert.Equal("", vm.SelectedQuickPreset.Id);
        Assert.Equal("", settings.QuickTranslatePresetId);
        Assert.Equal("", settings.Options.Preset);

        var reloaded = SettingsService.Load();
        Assert.Equal("", reloaded.QuickTranslatePresetId);
        Assert.Equal("", reloaded.Options.Preset);

        // If the user had already switched SelectedQuickPreset away from baseline before deleting baseline, IsDirty stays true.
        var s2 = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            Options = new TranslationOptions { Presets = [new TranslationPreset { Id = "a", Name = "A" }, new TranslationPreset { Id = "b", Name = "B" }] },
            QuickTranslatePresetId = "b",
        };
        using var vm2 = new SettingsViewModel(new SettingsService(s2), http);
        vm2.SelectedQuickPreset = vm2.QuickPresetChoices.First(c => c.Id == "a");
        Assert.True(vm2.IsDirty);
        vm2.Presets.SelectedPreset = vm2.Presets.Items.First(p => p.Id == "b");
        vm2.Presets.DeletePresetCommand.Execute(null);
        vm2.Presets.DeletePresetCommand.Execute(null);
        Assert.True(vm2.IsDirty);
        Assert.Equal("a", vm2.SelectedQuickPreset.Id);
    });

    [Fact]
    public void FailedSavePreservesLiveErrorAndRevertsPreviewedAppearanceOnDispose() => WithTempHome(dir =>
    {
        var theme = new RecordingThemeApplier();
        var lang = new RecordingLanguageApplier();
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            Theme = ThemeMode.Light,
            UiLanguage = "en",
        };
        var svc = new SettingsService(settings);
        using var http = new HttpClient();
        var vm = new SettingsViewModel(svc, http, themeApplier: theme, languageApplier: lang);

        // First save succeeds and updates the saved baseline appearance to Dark / fr.
        vm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.Dark);
        vm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "fr");
        vm.SaveCommand.Execute(null);
        Assert.Equal("", vm.Error);

        // Force subsequent Save() to fail, then preview System / ja and try Save.
        File.Delete(AppSettings.FilePath);
        Directory.CreateDirectory(AppSettings.FilePath);
        vm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.System);
        vm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "ja");
        var republished = 0;
        vm.LabelRefreshRequested += () => republished++;

        vm.SaveCommand.Execute(null);
        Assert.Contains("Running on the new settings, but saving failed", vm.Error);
        Assert.Equal(1, republished);
        Assert.Equal(ThemeMode.System, settings.Theme);
        Assert.Equal("ja", settings.UiLanguage);

        // Closing/Disposing after failed save reverts appliers and settings back to last saved Dark / fr.
        theme.Applied.Clear();
        lang.Applied.Clear();
        vm.Dispose();
        Assert.Equal([ThemeMode.Dark], theme.Applied);
        Assert.Equal(["fr"], lang.Applied);
        Assert.Equal(ThemeMode.Dark, settings.Theme);
        Assert.Equal("fr", settings.UiLanguage);
    });

    [Fact]
    public void SettingsSaveClampsTransliterationAlternativesAndNormalizesNullNumericInputs() => WithTempHome(dir =>
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
        };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);

        vm.TransliterationMaxChars = -25m;
        vm.AlternativesCount = 9m;
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, settings.TransliterationMaxChars);
        Assert.Equal(5, settings.Options.AlternativesCount);
        Assert.Equal(0m, vm.TransliterationMaxChars);
        Assert.Equal(5m, vm.AlternativesCount);

        vm.AlternativesCount = 0m;
        vm.SaveCommand.Execute(null);
        Assert.Equal(1, settings.Options.AlternativesCount);
        Assert.Equal(1m, vm.AlternativesCount);

        // Even when Save fails, cleared null numeric fields normalize back to their clamped persisted values.
        Directory.CreateDirectory(Path.Combine(dir, "settings.json"));
        var diskSettings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
        };
        using var failVm = new SettingsViewModel(new SettingsService(diskSettings), http);
        failVm.LimitMaxTokens = true;
        failVm.ChunkLongInput = true;
        failVm.SpeechPricePerMinute = null;
        failVm.SoundPricePerMChars = null;
        failVm.SoundCacheEntries = null;
        failVm.TransliterationMaxChars = null;
        failVm.AlternativesCount = null;
        failVm.AutoInsightsMaxChars = null;
        failVm.InsightsMaxWords = null;
        failVm.InsightsVariantsPerWord = null;
        failVm.Temperature = null;
        failVm.MaxTokens = null;
        failVm.ChunkThreshold = null;
        failVm.LocalChunkThreshold = null;
        failVm.SidebarWidth = null;

        failVm.SaveCommand.Execute(null);
        Assert.Equal(0m, failVm.SpeechPricePerMinute);
        Assert.Equal(0m, failVm.SoundPricePerMChars);
        Assert.Equal(20m, failVm.SoundCacheEntries);
        Assert.Equal(400m, failVm.TransliterationMaxChars);
        Assert.Equal(3m, failVm.AlternativesCount);
        Assert.Equal((decimal)AppSettings.DefaultAutoInsightsMaxChars, failVm.AutoInsightsMaxChars);
        Assert.Equal((decimal)AppSettings.DefaultInsightsMaxWords, failVm.InsightsMaxWords);
        Assert.Equal((decimal)AppSettings.DefaultInsightsVariantsPerWord, failVm.InsightsVariantsPerWord);
        Assert.Equal(0.2m, failVm.Temperature);
        Assert.Equal(4096m, failVm.MaxTokens);
        Assert.Equal((decimal)TextChunker.LongInputThreshold, failVm.ChunkThreshold);
        Assert.Equal((decimal)TextChunker.LocalLongInputThreshold, failVm.LocalChunkThreshold);
        Assert.Equal((decimal)AppSettings.DefaultSidebarWidth, failVm.SidebarWidth);
    });

    [Fact]
    public void ValidateDetailedRejectsCaseInsensitiveDuplicateCustomHeaders()
    {
        ProviderConfig[] providers =
        [
            new() { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
        ];

        var dup = SettingsValidator.ValidateDetailed(
            providers,
            [],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: null,
            [("X-Trace", "1"), ("  x-trace ", "2")]);
        Assert.NotNull(dup);
        Assert.Equal(ProviderErrors.ProvidersTab, dup!.TabIndex);
        Assert.Equal(Loc.T("Validation_CustomHeaderInvalid", "x-trace"), dup.Message);

        // Save in SettingsViewModel also surfaces the duplicate header error on the Providers tab.
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" }],
            CustomHeaders =
            [
                new CustomHeader { Name = "X-Trace", Value = "1" },
                new CustomHeader { Name = "x-trace", Value = "2" },
            ],
        };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        vm.SettingsTab = 3;
        vm.SaveCommand.Execute(null);
        Assert.Equal(ProviderErrors.ProvidersTab, vm.SettingsTab);
        Assert.Equal(Loc.T("Validation_CustomHeaderInvalid", "x-trace"), vm.Error);
    }

    [Fact]
    public void OnCatalogsLoadedForwardsPriceStatusFlagAndBaselinePreservation()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" }],
        };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        vm.Providers.Row("OpenAI")!.ChatCatalog =
        [
            new ModelListing("gpt-4o", 2.5, 10.0),
            new ModelListing("gpt-4o-mini", 0.5, 2.0),
        ];

        vm.Providers.ModelStatus = "Ready.";
        vm.Providers.Rows[0].Model = "gpt-4o-mini";
        Assert.True(vm.IsDirty);
        vm.OnCatalogsLoaded(preserveCleanBaseline: false, reportPriceStatus: false);
        Assert.True(vm.IsDirty);
        Assert.True(vm.Slots.HasPublishedPrices);
        Assert.Equal("Ready.", vm.Providers.ModelStatus);

        vm.OnCatalogsLoaded(preserveCleanBaseline: true, reportPriceStatus: true);
        Assert.False(vm.IsDirty);
        Assert.Contains(Loc.T("SettingsVM_Slots_PricesFromListing", 0.5, 2.0), vm.Providers.ModelStatus);
    }

    [Fact]
    public void SettingsValidatorRejectsEmptyHostHttpUrls()
    {
        Assert.False(SettingsValidator.IsHttp("https:///v1"));
        Assert.False(SettingsValidator.IsHttp("http://:8080/v1"));

        var badBaseUrl = SettingsValidator.ValidateDetailed(
            [new ProviderConfig { Name = "OpenAI", BaseUrl = "https:///v1", Model = "gpt-4o" }],
            [],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: null,
            customHeaders: []);
        Assert.NotNull(badBaseUrl);
        Assert.Equal(ProviderErrors.ProvidersTab, badBaseUrl!.TabIndex);

        var validProvider = new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" };
        var badSpeechUrl = SettingsValidator.ValidateDetailed(
            [validProvider],
            [],
            speechUrl: "https:///v1/audio/transcriptions",
            soundUrl: null,
            proxyUrl: null,
            customHeaders: []);
        Assert.NotNull(badSpeechUrl);
        Assert.Equal(ProviderErrors.SpeechTab, badSpeechUrl!.TabIndex);

        var badSoundUrl = SettingsValidator.ValidateDetailed(
            [validProvider],
            [],
            speechUrl: null,
            soundUrl: "http://:8080/v1/audio/speech",
            proxyUrl: null,
            customHeaders: []);
        Assert.NotNull(badSoundUrl);
        Assert.Equal(ProviderErrors.SpeechTab, badSoundUrl!.TabIndex);
    }

    [Fact]
    public void SettingsViewModelRapidAppearancePreviewSaveFailureAndExtremeNumericBoundaries() => WithTempHome(dir =>
    {
        var theme = new RecordingThemeApplier();
        var lang = new RecordingLanguageApplier();
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" }],
            Theme = ThemeMode.Light,
            UiLanguage = "en",
        };
        var svc = new SettingsService(settings);
        using var http = new HttpClient();
        var vm = new SettingsViewModel(svc, http, themeApplier: theme, languageApplier: lang);

        // Rapid multi-step appearance previews followed by a failed Save must keep rollback intact for Cancel/Dispose.
        Directory.CreateDirectory(AppSettings.FilePath);
        vm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.Dark);
        vm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.System);
        vm.SelectedTheme = SettingsViewModel.ThemeChoices.First(c => c.Value == ThemeMode.Dark);
        vm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "ja");
        vm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "de");
        vm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "fr");

        vm.SaveCommand.Execute(null);
        Assert.Contains("saving failed", vm.Error);

        theme.Applied.Clear();
        lang.Applied.Clear();
        vm.CancelCommand.Execute(null);
        Assert.Equal([ThemeMode.Light], theme.Applied);
        Assert.Equal(["en"], lang.Applied);
        Assert.Equal(ThemeMode.Light, settings.Theme);
        Assert.Equal("en", settings.UiLanguage);

        theme.Applied.Clear();
        lang.Applied.Clear();
        vm.Dispose();
        Assert.Empty(theme.Applied);
        Assert.Empty(lang.Applied);

        // Boundary clamping for negative and huge decimals across all numeric fields.
        Directory.Delete(AppSettings.FilePath);
        var boundSettings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" }],
        };
        using var boundVm = new SettingsViewModel(new SettingsService(boundSettings), http);
        boundVm.LimitMaxTokens = true;
        boundVm.ChunkLongInput = true;

        boundVm.SpeechPricePerMinute = -10m;
        boundVm.SoundPricePerMChars = -0.01m;
        boundVm.SoundCacheEntries = -5m;
        boundVm.TransliterationMaxChars = -1m;
        boundVm.AlternativesCount = -3m;
        boundVm.AutoInsightsMaxChars = -100m;
        boundVm.InsightsMaxWords = -50m;
        boundVm.InsightsVariantsPerWord = 0m;
        boundVm.Temperature = -2m;
        boundVm.MaxTokens = -50m;
        boundVm.ChunkThreshold = 100m;
        boundVm.LocalChunkThreshold = 100m;
        boundVm.SidebarWidth = 10m;

        boundVm.SaveCommand.Execute(null);
        Assert.Equal("", boundVm.Error);
        Assert.Equal(0d, boundSettings.SpeechPricePerMinute);
        Assert.Equal(0d, boundSettings.SoundPricePerMChars);
        Assert.Equal(0, boundSettings.SoundCacheEntries);
        Assert.Equal(0, boundSettings.TransliterationMaxChars);
        Assert.Equal(1, boundSettings.Options.AlternativesCount);
        Assert.Equal(0, boundSettings.AutoInsightsMaxChars);
        Assert.Equal(AppSettings.MinInsightsMaxWords, boundSettings.InsightsMaxWords);
        Assert.Equal(AppSettings.MinInsightsVariantsPerWord, boundSettings.InsightsVariantsPerWord);
        Assert.Equal(0.0, boundSettings.Temperature);
        Assert.Equal(1, boundSettings.MaxTokens);
        Assert.Equal(500, boundSettings.ChunkThreshold);
        Assert.Equal(500, boundSettings.LocalChunkThreshold);
        Assert.Equal(AppSettings.MinSidebarWidth, boundSettings.SidebarWidth);

        boundVm.SpeechPricePerMinute = decimal.MaxValue;
        boundVm.SoundPricePerMChars = decimal.MaxValue;
        boundVm.SoundCacheEntries = 999_999m;
        boundVm.TransliterationMaxChars = 99_999_999_999m;
        boundVm.AlternativesCount = 999m;
        boundVm.AutoInsightsMaxChars = 99_999_999_999m;
        boundVm.InsightsMaxWords = 999_999m;
        boundVm.InsightsVariantsPerWord = 999_999m;
        boundVm.Temperature = 999m;
        boundVm.MaxTokens = 99_999_999_999m;
        boundVm.ChunkThreshold = 99_999_999m;
        boundVm.LocalChunkThreshold = 99_999_999m;
        boundVm.SidebarWidth = 99_999m;

        boundVm.SaveCommand.Execute(null);
        Assert.Equal("", boundVm.Error);
        Assert.Equal(1_000_000_000d, boundSettings.SpeechPricePerMinute);
        Assert.Equal(1_000_000_000d, boundSettings.SoundPricePerMChars);
        Assert.Equal(AppSettings.MaxSoundCacheEntries, boundSettings.SoundCacheEntries);
        Assert.Equal(int.MaxValue, boundSettings.TransliterationMaxChars);
        Assert.Equal(5, boundSettings.Options.AlternativesCount);
        Assert.Equal(int.MaxValue, boundSettings.AutoInsightsMaxChars);
        Assert.Equal(AppSettings.MaxInsightsMaxWords, boundSettings.InsightsMaxWords);
        Assert.Equal(AppSettings.MaxInsightsVariantsPerWord, boundSettings.InsightsVariantsPerWord);
        Assert.Equal(2.0, boundSettings.Temperature);
        Assert.Equal(int.MaxValue, boundSettings.MaxTokens);
        Assert.Equal(1_000_000, boundSettings.ChunkThreshold);
        Assert.Equal(1_000_000, boundSettings.LocalChunkThreshold);
        Assert.Equal(AppSettings.MaxSidebarWidth, boundSettings.SidebarWidth);
        Assert.Equal((decimal)int.MaxValue, boundVm.MaxTokens);
        Assert.Equal(1_000_000m, boundVm.ChunkThreshold);
        Assert.Equal((decimal)AppSettings.MaxSidebarWidth, boundVm.SidebarWidth);
    });

    [Fact]
    public void DeletingBaselineQuickPresetWhileAnotherIsSelectedAllowsRevertToClean() => WithTempHome(_ =>
    {
        var p1 = new TranslationPreset { Id = "p1", Name = "First" };
        var p2 = new TranslationPreset { Id = "p2", Name = "Second" };
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" }],
            Options = new TranslationOptions { Presets = [p1, p2] },
            QuickTranslatePresetId = "p2",
        };
        var svc = new SettingsService(settings);
        svc.Save();
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(svc, http);

        vm.SelectedQuickPreset = vm.QuickPresetChoices.First(c => c.Id == "p1");
        Assert.True(vm.IsDirty);

        // Deleting baseline p2 clears QuickTranslatePresetId on disk to "".
        vm.Presets.SelectedPreset = p2;
        vm.Presets.DeletePresetCommand.Execute(null);
        vm.Presets.DeletePresetCommand.Execute(null);
        Assert.Equal("", settings.QuickTranslatePresetId);

        // Switching QuickTranslatePreset back to Default ("") matches disk and must clear IsDirty.
        vm.SelectedQuickPreset = vm.QuickPresetChoices.First(c => c.Id == "");
        Assert.False(vm.IsDirty);
    });

    sealed class ControllableUpdateService(Func<CancellationToken, Task<UpdateResponse?>> check) : IUpdateService
    {
        public Task<UpdateResponse?> CheckForUpdates() => check(CancellationToken.None);
        public Task<UpdateResponse?> CheckForUpdates(CancellationToken cancellationToken) => check(cancellationToken);
    }

    [AvaloniaFact]
    public async Task AboutViewModelLifecycleRetryDisposeLinksAndDiscoveredUpdateSync()
    {
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");

            // 1. IsChecking / CanCheck transitions, real timeout -> SettingsVM_About_TimedOut + Footer_Retry + Loc refresh.
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<UpdateResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var meta = new AppMetadata { APILink = "https://api.example.invalid/releases/latest", Version = SemanticVersion.Parse("1.0.0") };
            using var about = new AboutViewModel(
                meta,
                new ControllableUpdateService(async ct =>
                {
                    started.TrySetResult();
                    return await release.Task.WaitAsync(ct);
                }),
                new AppSettings());

            Assert.True(about.CanCheck);
            Assert.False(about.IsChecking);
            Assert.Equal(Loc.T("Settings_About_CheckUpdates_Label"), about.CheckButtonLabel);

            var checkTask = about.CheckCommand.ExecuteAsync(null);
            await WithTimeout(started.Task, "about check started");
            Assert.True(about.IsChecking);
            Assert.False(about.CanCheck);
            Assert.False(about.CheckCommand.CanExecute(null));
            Assert.Equal(Loc.T("SettingsVM_About_Checking"), about.Status);

            // Simulate internal 15s timeout (OperationCanceledException while AboutViewModel's own checkCts was not cancelled).
            release.SetException(new OperationCanceledException("internal timeout"));
            await WithTimeout(checkTask, "about check timeout");

            Assert.False(about.IsChecking);
            Assert.True(about.CanCheck);
            Assert.True(about.StatusIsError);
            Assert.Equal(Loc.T("SettingsVM_About_TimedOut"), about.Status);
            Assert.Equal(Loc.T("Footer_Retry"), about.CheckButtonLabel);

            // Language switch updates CheckButtonLabel (Retry).
            var changed = new List<string>();
            about.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };
            Loc.Instance.Apply("de");
            Assert.Equal(Loc.T("Footer_Retry"), about.CheckButtonLabel);
            Assert.Contains(nameof(AboutViewModel.CheckButtonLabel), changed);
            Loc.Instance.Apply("en");

            // 2. UpdateSummary normalizes "v" / "V" tag prefixes without producing "vv".
            var vPrefixed = new UpdateResponse("V2.5.0", "https://github.com/hakata-project/hakata/releases/tag/v2.5.0", "notes");
            using var aboutWithUpdate = new AboutViewModel(
                meta,
                new ControllableUpdateService(_ => Task.FromResult<UpdateResponse?>(vPrefixed)),
                new AppSettings(),
                initialUpdate: vPrefixed);
            Assert.True(aboutWithUpdate.HasUpdate);
            Assert.Equal(Loc.T("SettingsVM_About_UpdateAvailable", "2.5.0", aboutWithUpdate.VersionLabel), aboutWithUpdate.UpdateSummary);
            Assert.DoesNotContain("vv", aboutWithUpdate.UpdateSummary, StringComparison.OrdinalIgnoreCase);

            // 3. Dispose cancels in-flight check quietly without surfacing SettingsVM_About_TimedOut.
            var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observedCt = default;
            var disposableAbout = new AboutViewModel(
                meta,
                new ControllableUpdateService(async ct =>
                {
                    observedCt = ct;
                    disposeStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return null;
                }),
                new AppSettings());
            var inFlight = disposableAbout.CheckCommand.ExecuteAsync(null);
            await WithTimeout(disposeStarted.Task, "disposable about check started");
            disposableAbout.Dispose();
            Assert.True(observedCt.IsCancellationRequested);
            await WithTimeout(inFlight, "disposable about check stopped");
            Assert.False(disposableAbout.StatusIsError);
            Assert.NotEqual(Loc.T("SettingsVM_About_TimedOut"), disposableAbout.Status);

            // 4. OpenRepository & Open reject non-https / local / UserInfo links with SettingsVM_About_OpenBrowserFailed + StatusIsError = true.
            foreach (var badRepo in new[]
            {
                "http://github.com/hakata-project/hakata",
                "https://127.0.0.1/hakata-project/hakata",
                "https://user@github.com/hakata-project/hakata",
            })
            {
                using var linkAbout = new AboutViewModel(
                    new AppMetadata { RepositoryLink = badRepo, APILink = meta.APILink },
                    new ControllableUpdateService(_ => Task.FromResult<UpdateResponse?>(null)),
                    new AppSettings());
                linkAbout.OpenRepositoryCommand.Execute(null);
                Assert.True(linkAbout.StatusIsError);
                Assert.Equal(Loc.T("SettingsVM_About_OpenBrowserFailed", badRepo), linkAbout.Status);
            }

            // Exercise the shared Open() helper used by OpenLicenseCommand with untrusted URLs without launching a browser.
            Assert.True(about.OpenLicenseCommand.CanExecute(null));
            var openMethod = typeof(AboutViewModel).GetMethod("Open",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(openMethod);
            openMethod!.Invoke(about, ["http://www.gnu.org/licenses/agpl-3.0.html"]);
            Assert.True(about.StatusIsError);
            Assert.Equal(Loc.T("SettingsVM_About_OpenBrowserFailed", "http://www.gnu.org/licenses/agpl-3.0.html"), about.Status);

            // 5. NoReleaseFeed preserves HasUpdate == false even if initialUpdate is passed.
            using var noFeedAbout = new AboutViewModel(
                new AppMetadata { APILink = "" },
                new ControllableUpdateService(_ => Task.FromResult<UpdateResponse?>(vPrefixed)),
                new AppSettings(),
                initialUpdate: vPrefixed);
            Assert.True(noFeedAbout.NoReleaseFeed);
            Assert.False(noFeedAbout.HasUpdate);

            // 6. SettingsService.DiscoveredUpdate seeds SettingsViewModel.About and syncs updates/clears with Chrome.HasUpdate.
            var discovered = new UpdateResponse("v9.8.0", "https://github.com/hakata-project/hakata/releases/tag/v9.8.0", "notes");
            var syncSettings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", Model = "m" }],
            };
            using var syncSvc = new SettingsService(syncSettings) { DiscoveredUpdate = discovered };
            using var syncHttp = new HttpClient();
            using (var settingsVm = new SettingsViewModel(syncSvc, syncHttp))
            {
                Assert.True(settingsVm.About.HasUpdate);
                Assert.Contains("9.8.0", settingsVm.About.UpdateSummary);

                UpdateResponse? lastPublished = discovered;
                settingsVm.DiscoveredUpdateChanged += u => lastPublished = u;
                settingsVm.About.ClearIgnoredUpdate("9.8.0");
                Assert.False(settingsVm.About.HasUpdate);
                Assert.Null(syncSvc.DiscoveredUpdate);
                Assert.Null(lastPublished);
            }

            // IgnoredUpdateTag suppresses seeding DiscoveredUpdate (case-insensitive, ignoring "v").
            syncSvc.DiscoveredUpdate = discovered;
            syncSettings.IgnoredUpdateTag = "V9.8.0";
            using (var ignoredVm = new SettingsViewModel(syncSvc, syncHttp))
            {
                Assert.False(ignoredVm.About.HasUpdate);
            }

            var chrome = new ChromeViewModel(syncSvc, _ => { }, () => { });
            chrome.ShowUpdate("9.8.0");
            Assert.True(chrome.HasUpdate);
            chrome.ShowUpdate("");
            Assert.False(chrome.HasUpdate);

            // 7. TimeoutException maps to SettingsVM_About_TimedOut with StatusIsError = true.
            using var timeoutExAbout = new AboutViewModel(
                meta,
                new ControllableUpdateService(_ => Task.FromException<UpdateResponse?>(new TimeoutException("request timed out"))),
                new AppSettings());
            await timeoutExAbout.CheckCommand.ExecuteAsync(null);
            Assert.True(timeoutExAbout.StatusIsError);
            Assert.Equal(Loc.T("SettingsVM_About_TimedOut"), timeoutExAbout.Status);
            Assert.Equal(Loc.T("Footer_Retry"), timeoutExAbout.CheckButtonLabel);

            // 8. Non-cancellation fault after Dispose preserves SettingsService.DiscoveredUpdate and Chrome.HasUpdate.
            syncSvc.DiscoveredUpdate = discovered;
            chrome.ShowUpdate(discovered.Tag);
            var faultStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFault = new TaskCompletionSource<UpdateResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var faultAfterDisposeAbout = new AboutViewModel(
                meta,
                new ControllableUpdateService(async _ =>
                {
                    faultStarted.TrySetResult();
                    return await releaseFault.Task;
                }),
                syncSettings,
                initialUpdate: discovered,
                onUpdateChanged: u =>
                {
                    syncSvc.DiscoveredUpdate = u;
                    chrome.ShowUpdate(u?.Tag ?? "");
                });
            var faultTask = faultAfterDisposeAbout.CheckCommand.ExecuteAsync(null);
            await WithTimeout(faultStarted.Task, "fault-after-dispose check started");
            faultAfterDisposeAbout.Dispose();
            releaseFault.SetException(new HttpRequestException("network error"));
            await WithTimeout(faultTask, "fault-after-dispose check finished");

            Assert.Same(discovered, syncSvc.DiscoveredUpdate);
            Assert.True(chrome.HasUpdate);
            Assert.Equal(discovered.Tag, chrome.AvailableUpdate);
            Assert.False(faultAfterDisposeAbout.StatusIsError);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    }

    [Fact]
    public void AppBackgroundUpdateTagComparisonAndNeedsOnboarding()
    {
        // Case-insensitive tag comparison with/without "v" prefix.
        Assert.True(AboutViewModel.IsSameTag("v1.2.3", "1.2.3"));
        Assert.True(AboutViewModel.IsSameTag("V1.2.3", "v1.2.3"));
        Assert.True(AboutViewModel.IsSameTag("  v1.2.3  ", "1.2.3"));
        Assert.False(AboutViewModel.IsSameTag("v1.2.3", "1.2.4"));
        Assert.False(AboutViewModel.IsSameTag("", "1.2.3"));
        Assert.False(AboutViewModel.IsSameTag(null, "1.2.3"));

        // NeedsOnboarding is true only when neither OnboardingCompleted nor HasProvider is true.
        var fresh = new AppSettings();
        Assert.True(fresh.NeedsOnboarding);

        var completed = new AppSettings { OnboardingCompleted = true };
        Assert.False(completed.NeedsOnboarding);

        var hasProvider = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", Model = "m" }],
        };
        Assert.False(hasProvider.NeedsOnboarding);
    }
}
