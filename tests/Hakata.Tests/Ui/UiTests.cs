using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Material.Icons;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata;

/// <summary>
/// UI tests that need the real windows: under [AvaloniaFact] the headless app is already
/// initialized (TestSupport.TestAppBuilder), so these run against Application.Current.
/// </summary>
public partial class UiTests : SelfTestBase
{
    /// <summary>
    /// Clicks a history row's star through the visual tree: that command is reached with a
    /// ReflectionBinding, which the compiler cannot check, so it needs a live window to prove it works.
    /// </summary>
    [AvaloniaFact]
    public void RowTest()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        var history = services.GetRequiredService<History>();
        var target = history.Entries.FirstOrDefault(e => !e.Favorite);
        if (target is null)
        {
            // self-seeding: a fresh private home has no history, so add one non-favorite and one
            // favorite entry through the store, mirroring how MetaTest seeds its entry, so both
            // star states render. An explicit HAKATA_HOME with entries still wins.
            history.Add(new HistoryEntry { Source = "rowtest", Output = "rowtest output", From = "en", To = "en", Favorite = false });
            history.Add(new HistoryEntry { Source = "rowtest fav", Output = "rowtest favorite", From = "en", To = "en", Favorite = true });
            window.ViewModel.History.Refresh(); // the sidebar binds the VM's collection, not the store's
            target = history.Entries.FirstOrDefault(e => !e.Favorite);
        }
        Assert.NotNull(target); // a seeded HAKATA_HOME can also provide the entry

        window.Show();
        Pump(30);
        var stars = VisualExtensions.GetVisualDescendants(window)
            .OfType<IconButton>()
            .Where(b => b.Icon is MaterialIconKind.Star or MaterialIconKind.StarOutline)
            .ToList();
        var button = stars.FirstOrDefault(b => b.DataContext is HistoryRow r && ReferenceEquals(r.Entry, target));
        var bound = button?.Command is { } command && command.CanExecute(button.CommandParameter);
        if (bound) button!.Command!.Execute(button.CommandParameter);
        Pump(10);

        // the row keeps its control (Refresh syncs in place), so the swap only happens if the entry
        // notifies Favorite: exactly the filled star must now be the visible one (#0067)
        var shown = stars.Where(b => b.DataContext is HistoryRow r && ReferenceEquals(r.Entry, target) && b.IsVisible).ToList();
        var visible = shown.Select(b => b.Icon).ToList();
        var swapped = visible.Count == 1 && visible[0] == MaterialIconKind.Star;
        // and it must be the accent star, not the muted grey of the unfavorited one (#0068): the colour
        // comes from the .starred class, so compare against the resource the style reads
        var accent = Application.Current!.Resources.TryGetResource("AccentForeground", window.ActualThemeVariant, out var res)
            ? (res as ISolidColorBrush)?.Color
            : null;
        var shownColor = (shown.FirstOrDefault()?.Foreground as ISolidColorBrush)?.Color;
        var colored = accent is not null && shownColor == accent;
        Console.WriteLine($"rowtest: {stars.Count} star button(s), command bound={bound}, favorite={target!.Favorite}, visible stars=[{string.Join(",", visible)}], star colour={shownColor} accent={accent}");
        Assert.True(bound, "rowtest: the star command is bound and can execute");
        Assert.True(target.Favorite, "rowtest: clicking the star favorites the entry");
        Assert.True(swapped, "rowtest: the visible star swapped to the filled one");
        Assert.True(colored, "rowtest: the filled star wears the accent colour");
    }

    /// <summary>
    /// Regression check for issue #0022: the history row's meta line (target · age · cost) once drew
    /// its cost text over the row's favorite star in the 210px sidebar. The row is a 3-column grid
    /// (target trims in *, cost in Auto, star in Auto); this proves the columns never overlap by
    /// laying out the real window with a long target name plus a cost, then comparing the laid-out
    /// bounds of the cost TextBlock and the star IconButton.
    /// </summary>
    [AvaloniaFact]
    public void MetaTest()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        window.Show();
        Pump(10);

        // worst case for the old stack layout: a long target label, a live cost and an unfavorite
        // entry (so the outline star is visible). Added straight to the bound collection, not the
        // store, so the harness home stays empty.
        var entry = new HistoryEntry { To = "zh_tw", Source = "metatest", Cost = 0.0123, Favorite = false };
        var row = new HistoryRow(entry);
        window.ViewModel.History.Rows.Add(row);
        Pump(20);

        var descendants = VisualExtensions.GetVisualDescendants(window).ToList();
        var cost = descendants.OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == entry.CostShort);
        var star = descendants.OfType<IconButton>()
            .FirstOrDefault(b => ReferenceEquals(b.DataContext, row) && b.IsVisible);
        Assert.True(cost is not null, $"metatest: row not realized (cost text '{entry.CostShort}' not found)");
        Assert.True(star is not null, "metatest: star button not found");

        // both bounds are parent-relative; map their top-left corners into window space first
        var costLeft = cost!.TranslatePoint(new Point(0, 0), window) ?? default;
        var starLeft = star!.TranslatePoint(new Point(0, 0), window) ?? default;
        var costRight = costLeft.X + cost.Bounds.Width;
        const double epsilon = 0.5;
        var overlap = costRight > starLeft.X + epsilon;
        Console.WriteLine($"{(overlap ? "OVERLAP" : "ok"),-8} cost right={costRight:0.#} star left={starLeft.X:0.#} " +
                          $"(target='{entry.Target}' ago='{entry.AgoShort}' cost='{entry.CostShort}')");
        Assert.False(overlap, $"metatest: cost text overlaps the star (cost right={costRight:0.#} star left={starLeft.X:0.#})");
    }

    /// <summary>Steps the window through awkward sizes and checks the layout never overflows its client area.</summary>
    [AvaloniaFact]
    public void ResizeTest()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        window.Width = 1200;
        window.Height = 820;
        window.Show();
        Pump(20);

        var sizes = new (int W, int H)[]
        {
            (1200, 820), (900, 560), (760, 480), (1600, 1000), (1600, 560), (980, 1400), (1100, 400),
        };
        var failures = new List<string>();
        var content = window.Content as Control;
        Assert.True(content is not null, "resize: window has no content");

        foreach (var (w, h) in sizes)
        {
            try
            {
                // Resize through the layout system: TopLevel.ClientSize has no public setter.
                content!.Measure(new Size(w, h));
                content.Arrange(new Rect(0, 0, w, h));
                Pump(6);
                content.Measure(new Size(w, h));
                content.Arrange(new Rect(0, 0, w, h));

                var overflows = content.Bounds.Width > w + 0.5 || content.Bounds.Height > h + 0.5;
                if (overflows) failures.Add($"resizetest: {w}x{h} -> content {content.Bounds.Width:0}x{content.Bounds.Height:0} overflows");
                Console.WriteLine($"{(overflows ? "OVERFLOW" : "ok"),-8} {w}x{h} -> content {content.Bounds.Width:0}x{content.Bounds.Height:0}");
                RenderTo(content, new Size(w, h), Scratch($"resize-{w}x{h}.png"));
            }
            catch (Exception e)
            {
                failures.Add($"resizetest: resizing to {w}x{h}: {e.GetType().Name}: {e.Message}");
                Console.WriteLine($"FAIL     resizing to {w}x{h}: {e.GetType().Name}: {e.Message}");
            }
        }
        Console.WriteLine(failures.Count == 0 ? "resize: layout stable" : $"resize: {failures.Count} problem(s)");
        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    /// <summary>
    /// Opens the settings dialog and checks the help icons: the footnotes live in their tooltip and
    /// their automation name, so a missing explanation is the whole feature failing silently.
    /// </summary>
    [AvaloniaFact]
    public void SettingsTest()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<SettingsWindow>();
        window.Show();
        Pump(20);

        // the dialog is a tab strip now: a page that was never selected has no laid-out children, so
        // every page is visited and its help icons and pickers are collected from there
        var tabs = VisualExtensions.GetVisualDescendants(window)
            .OfType<TabControl>()
            .FirstOrDefault();
        var icons = new List<HelpDot>();
        var boxes = new List<ModelPicker>();
        for (var page = 0; page < (tabs?.ItemCount ?? 1); page++)
        {
            if (tabs is not null) tabs.SelectedIndex = page;
            Pump(8);
            var shown = VisualExtensions.GetVisualDescendants(tabs ?? (Visual)window)
                .OfType<HelpDot>()
                .ToList();
            icons.AddRange(shown);
            // every model picker, including the provider rows built from a template, uses ModelPicker (backed by PickerList)
            boxes.AddRange(VisualExtensions.GetVisualDescendants(tabs ?? (Visual)window)
                .OfType<ModelPicker>()
                .Where(b => !boxes.Contains(b)));
            Render(window, Scratch($"settings-{page}.png"));
        }
        if (tabs is not null) tabs.SelectedIndex = 0;
        Pump(8);
        var silent = icons.Where(i => ToolTip.GetTip(i) is not string { Length: > 8 }
                                        || i.Bounds.Width <= 0).ToList();
        Render(window, Scratch("settings.png"));
        // the tightest size the window allows: the provider card is the first thing to squeeze.
        // A shown window cannot be re-measured here, so this is a second one.
        var tight = new SettingsWindow();
        tight.Width = tight.MinWidth;
        tight.Height = tight.MinHeight;
        tight.Show();
        Pump(12);
        Render(tight, Scratch("settings-min.png"));
        tight.Close();
        Console.WriteLine($"settings: {icons.Count} help icon(s), {silent.Count} without a tooltip, " +
                          $"{boxes.Count} picker(s)");
        Assert.True(icons.Count >= 6 && silent.Count == 0 && boxes.Count >= 7,
            $"settings: {icons.Count} help icon(s) ({silent.Count} silent), {boxes.Count} picker(s)");
    }

    /// <summary>
    /// Scrolls a model picker through a list of mixed-length ids and checks the drop-down keeps one
    /// width. The Fluent template sizes the popup to the widest row it has built, so a virtualized
    /// list made it stretch to the long ids and shrink back to the short ones.
    /// </summary>
    [AvaloniaFact]
    public void PopupTest()
    {
        // short ids first, long "provider · model" labels last: they only enter the list once scrolled to
        var items = Enumerable.Range(0, 40).Select(i => i < 20 ? $"short-{i}" : $"a-very-long-provider · extremely-long-model-id-{i}").ToList();
        var box = new AutoCompleteBox
        {
            Width = 150, ItemsSource = items, MinimumPrefixLength = 0,
            FilterMode = AutoCompleteFilterMode.Contains,
        };
        var window = new Window { Width = 620, Height = 420, Content = new StackPanel { Children = { box } } };
        window.Show();
        Pump(10);
        box.IsDropDownOpen = true;
        Pump(10);

        var popup = VisualExtensions.GetVisualDescendants(box)
            .OfType<Popup>().FirstOrDefault();
        var list = popup?.Child is null ? null : VisualExtensions.GetVisualDescendants(popup.Child)
            .OfType<ListBox>().FirstOrDefault();
        var scroll = list is null ? null : VisualExtensions.GetVisualDescendants(list)
            .OfType<ScrollViewer>().FirstOrDefault();
        Assert.True(popup?.Child is Control, "popuptest: no drop-down opened");
        Assert.True(list is not null && scroll is not null, "popuptest: no list or scroll viewer in the drop-down");
        var content = (Control)popup!.Child!;

        var widths = new List<double>();
        for (var offset = 0d; offset <= scroll!.Extent.Height; offset += scroll.Viewport.Height / 2)
        {
            scroll.Offset = new Vector(0, offset);
            Pump(4);
            widths.Add(content.Bounds.Width);
        }

        var spread = widths.Max() - widths.Min();
        var rows = VisualExtensions.GetVisualDescendants(list!).OfType<ListBoxItem>().ToList();
        Console.WriteLine($"popuptest: field {box.Bounds.Width:0}px, {rows.Count} row(s), drop-down widths {string.Join("/", widths.Distinct().Select(w => w.ToString("0")))}, spread {spread:0}px");
        var ok = spread <= 0.5 && content.Bounds.Width > box.Bounds.Width;
        Console.WriteLine(ok ? "popuptest: drop-down width stable and fits the long ids" : "popuptest: drop-down resizes while scrolling");
        Assert.True(ok, $"popuptest: drop-down width spread {spread:0}px while scrolling");
    }

    [AvaloniaFact]
    public void DiffTextBlockTest()
    {
        var diff = new Hakata.Controls.DiffTextBlock
        {
            OldText = "Hello world",
            NewText = "Hello brave world",
            ShowDiff = true,
        };
        var window = new Window { Width = 400, Height = 200, Content = diff };
        window.Show();
        Pump(4);

        Assert.NotNull(diff.Inlines);
        Assert.True(diff.Inlines!.Count >= 3);
        var addedRuns = diff.Inlines.OfType<Avalonia.Controls.Documents.Run>()
            .Where(r => r.Text is not null && r.Text.Contains("brave") && r.Background is not null)
            .ToList();
        Assert.Single(addedRuns);

        diff.ShowDiff = false;
        Pump(2);
        var plainRuns = diff.Inlines.OfType<Avalonia.Controls.Documents.Run>().ToList();
        Assert.Single(plainRuns);
        Assert.Equal("Hello brave world", plainRuns[0].Text);
        window.Close();
    }

    /// <summary>
    /// The update window: the view model's derived text (version chip, notes fallback and trim), then a
    /// live window proving the XAML builds a plain-text notes block bound to the release notes.
    /// </summary>
    [AvaloniaFact]
    public void UpdaterTest()
    {
        var metadata = new AppMetadata();
        var vm = new UpdateViewModel(
            new UpdateResponse("1.3.0", "https://example.invalid/x", ""), metadata);
        Assert.True(vm.NewVersion == "v1.3.0", $"NewVersion was '{vm.NewVersion}'");
        Assert.True(vm.ReleaseNotes == "No release notes were provided.", $"empty notes gave '{vm.ReleaseNotes}'");
        Assert.True(vm.VersionSummary.Contains(metadata.Version.ToString()), $"VersionSummary was '{vm.VersionSummary}'");
        Assert.True(!vm.HasStatus, "HasStatus true before any open attempt");
        var trimmed = new UpdateViewModel(
            new UpdateResponse("1.3.0", "https://example.invalid/x", "  ## What's new\n- a fix  "), metadata);
        Assert.True(trimmed.ReleaseNotes == "What's new\n• a fix", $"trimmed notes gave '{trimmed.ReleaseNotes}'");

        var window = new UpdaterWindow(vm);
        window.Show();
        Pump(20);
        var notes = VisualExtensions.GetVisualDescendants(window).OfType<ReleaseNotesView>().FirstOrDefault();
        Assert.True(notes is not null, "no notes view in the visual tree");
        Assert.True(notes?.Children.Count > 0, "the notes view was not filled");
        window.Close();
    }

    /// <summary>
    /// Arming an update restart marks the app as updating so a dirty Settings dialog does not cancel
    /// Shutdown() with a discard prompt while Update.exe waits for process exit.
    /// </summary>
    [AvaloniaFact]
    public void UpdateRestartBypassesDirtySettingsPrompt()
    {
        var app = Assert.IsType<App>(Application.Current);
        using var services = AppServices.Create();
        var settingsWindow = services.GetRequiredService<SettingsWindow>();
        var settingsVm = Assert.IsType<SettingsViewModel>(settingsWindow.DataContext);
        settingsWindow.Show();
        Pump(20);

        settingsVm.About.AutoCheck = !settingsVm.About.AutoCheck;
        Assert.True(settingsVm.IsDirty, "toggling AutoCheck must mark settings dirty");

        var updaterVm = new UpdateViewModel(
            new UpdateResponse("1.3.0", "https://example.invalid/x", "notes"),
            new AppMetadata(),
            new ArmedRestartInstaller());
        var updaterWindow = new UpdaterWindow(updaterVm);
        updaterWindow.Show();
        Pump(10);

        try
        {
            updaterVm.RestartCommand.Execute(null);
            Pump(10);
            Assert.True(app.IsUpdating, "RestartCommand must mark the app as updating");

            var cancelled = false;
            settingsWindow.Closing += (_, e) => cancelled = e.Cancel;
            settingsWindow.Close();
            Pump(10);
            Assert.False(cancelled, "dirty settings must not cancel close during an update restart");
            Assert.False(settingsWindow.IsVisible, "settings window must close during an update restart");
        }
        finally
        {
            app.IsUpdating = false;
            if (settingsWindow.IsVisible) settingsWindow.Close();
            if (updaterWindow.IsVisible) updaterWindow.Close();
        }
    }

    sealed class ArmedRestartInstaller : IUpdateInstaller
    {
        public bool IsAvailable => true;
        public bool CanStage => true;
        public bool HasPendingUpdate => true;
        public string? PendingVersion => "1.3.0";
        public System.Threading.Tasks.Task<string?> CheckAsync(System.Threading.CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.FromResult<string?>("1.3.0");
        public System.Threading.Tasks.Task<string?> DownloadAsync(IProgress<double> progress, System.Threading.CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.FromResult<string?>("1.3.0");
        public bool WaitExitThenApply() => true;
        public UpdateOutcome DiscardPending() => UpdateOutcome.Succeeded;
    }

    /// <summary>
    /// Every NumericUpDown in the settings dialog must render its up/down spinner pair at identical
    /// widths: the pair shares one StackPanel, so a wider button pushes its neighbour onto the
    /// control's rounded edge (#0086). Reads the laid-out widths of both template buttons.
    /// </summary>
    [AvaloniaFact]
    public void SpinTest()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<SettingsWindow>();
        try
        {
            window.Show();
            Pump(20);
            var tabs = VisualExtensions.GetVisualDescendants(window)
                .OfType<TabControl>().FirstOrDefault();
            var failures = new List<string>();
            for (var page = 0; page < (tabs?.ItemCount ?? 1); page++)
            {
                if (tabs is not null) tabs.SelectedIndex = page;
                Pump(8);
                foreach (var up in VisualExtensions.GetVisualDescendants(window)
                             .OfType<RepeatButton>()
                             .Where(b => b.Name == "PART_IncreaseButton"))
                {
                    var down = VisualExtensions.GetVisualDescendants((Visual)up.Parent!)
                                   .OfType<RepeatButton>()
                                   .FirstOrDefault(b => b.Name == "PART_DecreaseButton");
                    if (down is null) { failures.Add("spin: increase button without a decrease sibling"); Console.WriteLine($"spin: increase button without a decrease sibling"); continue; }
                    var ok = Math.Abs(up.Bounds.Width - down.Bounds.Width) < 0.05
                             && Math.Abs(up.Bounds.X + up.Bounds.Width - down.Bounds.X) < 0.05;
                    if (!ok) failures.Add($"spin: unequal pair up=[{up.Bounds.X:0.#}..{up.Bounds.Right:0.#}] down=[{down.Bounds.X:0.#}..{down.Bounds.Right:0.#}]");
                    Console.WriteLine($"{(ok ? "ok" : "UNEQUAL"),-7} up=[{up.Bounds.X:0.#}..{up.Bounds.Right:0.#}] down=[{down.Bounds.X:0.#}..{down.Bounds.Right:0.#}] gap={down.Bounds.X - up.Bounds.Right:0.#}");
                }
            }
            Console.WriteLine(failures.Count == 0 ? "spintest: spinner pairs identical" : $"spintest: {failures.Count} unequal pair(s)");
            Assert.True(failures.Count == 0, string.Join("; ", failures));
        }
        finally
        {
            window.Close();
        }
    }

    sealed class SpyKeyboardHost(Avalonia.Input.Platform.IClipboard? clipboard) : TranslateViewModel.IKeyboardHost
    {
        public int FocusCalls { get; private set; }
        public void FocusInput() => FocusCalls++;
        public System.Threading.Tasks.Task OpenSettingsAsync() => System.Threading.Tasks.Task.CompletedTask;
        public async System.Threading.Tasks.Task<string?> GetClipboardTextAsync() =>
            clipboard is { } cb ? await cb.TryGetTextAsync() : null;
        public async System.Threading.Tasks.Task<bool> SetClipboardTextAsync(string text)
        {
            if (clipboard is not { } cb) return false;
            await cb.SetTextAsync(text);
            return true;
        }
    }

    [AvaloniaFact]
    public void CopyButtonIsEnabledOnlyWhenHasOutput()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        window.Show();
        Pump(10);

        var copyButton = window.FindControl<Hakata.Views.Main.TranslationWorkspace>("WorkspaceView")?
            .FindControl<IconButton>("CopyButton");
        Assert.NotNull(copyButton);
        Assert.False(copyButton!.IsEnabled);

        window.ViewModel.OutputText = "bonjour";
        Pump(5);
        Assert.True(copyButton.IsEnabled);

        window.ViewModel.OutputText = "";
        Pump(5);
        Assert.False(copyButton.IsEnabled);

        window.Close();
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task PasteAsyncFocusesInputAndReportsEmptyClipboard()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        window.Show();
        Pump(10);

        var spy = new SpyKeyboardHost(window.Clipboard);
        window.ViewModel.KeyboardHost = spy;

        await window.Clipboard!.ClearAsync();
        await window.ViewModel.PasteAsync();
        Assert.Equal("Clipboard has no text", window.ViewModel.Status);
        Assert.Equal(0, spy.FocusCalls);

        await window.Clipboard.SetTextAsync("hello from clipboard");
        await window.ViewModel.PasteAsync();
        Assert.Equal("hello from clipboard", window.ViewModel.InputText);
        Assert.Equal(1, spy.FocusCalls);

        window.Close();
    }

    static IconButton OpenPresetFlyout(MainWindow window)
    {
        var saveBtn = window.FindControl<Hakata.Views.Main.TranslationOptionsBar>("OptionsBarView")?
            .FindControl<IconButton>("SavePresetButton");
        Assert.NotNull(saveBtn);
        Assert.NotNull(saveBtn!.Flyout);
        saveBtn.Flyout!.ShowAt(saveBtn);
        Pump(10);
        Assert.True(saveBtn.Flyout.IsOpen);
        return saveBtn;
    }

    static void ClickFlyoutButton(IconButton flyoutOwner, string label)
    {
        var button = Avalonia.VisualTree.VisualExtensions
            .GetVisualDescendants(((Avalonia.Controls.Flyout)flyoutOwner.Flyout!).Content as Avalonia.Visual
                ?? throw new InvalidOperationException("Flyout content is not a Visual"))
            .OfType<IconButton>()
            .FirstOrDefault(b => b.Label == label);
        Assert.NotNull(button);
        typeof(Avalonia.Controls.Button)
            .GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(button, null);
        Pump(10);
    }

    [AvaloniaFact]
    public void PresetFlyoutEnterSavesAndCloses()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var window = services.GetRequiredService<MainWindow>();
            window.Show();
            Pump(10);

            var saveBtn = OpenPresetFlyout(window);

            window.ViewModel.Presets.NewPresetName = "Gaming";
            Pump(5);
            window.NewPresetBox.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Enter,
            });
            Pump(10);

            Assert.Contains(window.ViewModel.Presets.Items, p => p.Name == "Gaming");
            Assert.Equal("", window.ViewModel.Presets.NewPresetName);
            Assert.False(saveBtn.Flyout!.IsOpen);

            window.Close();
        });
    }

    [AvaloniaFact]
    public void PresetFlyoutSaveButtonSavesAndCloses()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var window = services.GetRequiredService<MainWindow>();
            window.Show();
            Pump(10);

            var saveBtn = OpenPresetFlyout(window);

            window.ViewModel.Presets.NewPresetName = "Gaming";
            Pump(5);
            ClickFlyoutButton(saveBtn, "Save as preset");

            Assert.Contains(window.ViewModel.Presets.Items, p => p.Name == "Gaming");
            Assert.Equal("", window.ViewModel.Presets.NewPresetName);
            Assert.False(saveBtn.Flyout!.IsOpen);

            window.Close();
        });
    }

    [AvaloniaFact]
    public void PresetFlyoutRenameButtonClosesOnlyOnSuccess()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var window = services.GetRequiredService<MainWindow>();
            window.Show();
            Pump(10);

            var presets = window.ViewModel.Presets;
            presets.SelectedPreset = presets.Items[0];
            var existingOtherName = presets.Items[1].Name;

            var saveBtn = OpenPresetFlyout(window);

            // Duplicate name fails and keeps the flyout open.
            presets.NewPresetName = existingOtherName;
            Pump(5);
            ClickFlyoutButton(saveBtn, "Rename");
            Assert.True(saveBtn.Flyout!.IsOpen);
            Assert.NotEqual(existingOtherName, presets.SelectedPreset.Name);

            // Unique name succeeds and closes the flyout.
            presets.NewPresetName = "Renamed preset";
            Pump(5);
            ClickFlyoutButton(saveBtn, "Rename");
            Assert.Equal("Renamed preset", presets.SelectedPreset.Name);
            Assert.Equal("", presets.NewPresetName);
            Assert.False(saveBtn.Flyout.IsOpen);

            window.Close();
        });
    }

    [AvaloniaFact]
    public void SegmentedControlsShareTrackStyle()
    {
        using var services = AppServices.Create();
        var main = services.GetRequiredService<MainWindow>();
        main.Show();
        Pump(10);

        var basic = main.FindControl<Hakata.Views.Main.TranslationOptionsBar>("OptionsBarView")?
            .FindControl<ToggleButton>("BasicTier");
        var standard = main.FindControl<Hakata.Views.Main.TranslationOptionsBar>("OptionsBarView")?
            .FindControl<ToggleButton>("StandardTier");
        var allTab = main.FindControl<Hakata.Views.Main.HistorySidebar>("SidebarView")?
            .FindControl<ToggleButton>("AllTab");
        var favTab = main.FindControl<Hakata.Views.Main.HistorySidebar>("SidebarView")?
            .FindControl<ToggleButton>("FavTab");

        Assert.NotNull(basic);
        Assert.NotNull(standard);
        Assert.NotNull(allTab);
        Assert.NotNull(favTab);

        var basicSeg = VisualExtensions.GetVisualDescendants(basic!).OfType<Border>().FirstOrDefault(b => b.Name == "Seg");
        var standardSeg = VisualExtensions.GetVisualDescendants(standard!).OfType<Border>().FirstOrDefault(b => b.Name == "Seg");
        var allSeg = VisualExtensions.GetVisualDescendants(allTab!).OfType<Border>().FirstOrDefault(b => b.Name == "Seg");
        var favSeg = VisualExtensions.GetVisualDescendants(favTab!).OfType<Border>().FirstOrDefault(b => b.Name == "Seg");

        Assert.NotNull(basicSeg);
        Assert.NotNull(standardSeg);
        Assert.NotNull(allSeg);
        Assert.NotNull(favSeg);

        var accent = Application.Current!.Resources.TryGetResource("Accent", main.ActualThemeVariant, out var res)
            ? (res as ISolidColorBrush)?.Color
            : null;
        Assert.NotNull(accent);
        Assert.Equal(Colors.Transparent, (basicSeg!.Background as ISolidColorBrush)?.Color);
        Assert.Equal(accent, (standardSeg!.Background as ISolidColorBrush)?.Color);
        Assert.Equal(accent, (allSeg!.Background as ISolidColorBrush)?.Color);
        Assert.Equal(Colors.Transparent, (favSeg!.Background as ISolidColorBrush)?.Color);

        var darkControlBg = Application.Current!.Resources.TryGetResource("ControlBg", Avalonia.Styling.ThemeVariant.Dark, out var ctrlRes)
            ? (ctrlRes as ISolidColorBrush)?.Color
            : null;
        var darkWorkBg = Application.Current!.Resources.TryGetResource("WorkBg", Avalonia.Styling.ThemeVariant.Dark, out var workRes)
            ? (workRes as ISolidColorBrush)?.Color
            : null;
        Assert.NotNull(darkControlBg);
        Assert.NotNull(darkWorkBg);
        Assert.NotEqual(darkWorkBg, darkControlBg);
        var tracks = VisualExtensions.GetVisualDescendants(main)
            .OfType<Border>()
            .Where(b => b.Classes.Contains("segTrack") && !b.Classes.Contains("neutral"))
            .ToList();
        Assert.True(tracks.Count >= 2);
        var oldTheme = Application.Current.RequestedThemeVariant;
        Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        try
        {
            Pump(4);
            Assert.All(tracks, t => Assert.Equal(darkControlBg, (t.Background as ISolidColorBrush)?.Color));
        }
        finally
        {
            Application.Current.RequestedThemeVariant = oldTheme;
        }
        main.Close();

        var settings = services.GetRequiredService<SettingsWindow>();
        settings.Show();
        Pump(10);
        var tabs = VisualExtensions.GetVisualDescendants(settings).OfType<TabControl>().FirstOrDefault();
        if (tabs is not null) tabs.SelectedIndex = 3; // TranslationPage
        Pump(8);

        var exact = settings.FindControl<Hakata.Views.Settings.TranslationPage>("TranslationPageView")?
            .FindControl<ToggleButton>("ExactFidelityBtn");
        var balanced = settings.FindControl<Hakata.Views.Settings.TranslationPage>("TranslationPageView")?
            .FindControl<ToggleButton>("BalancedFidelityBtn");
        Assert.NotNull(exact);
        Assert.NotNull(balanced);
        var exactSeg = VisualExtensions.GetVisualDescendants(exact!).OfType<Border>().FirstOrDefault(b => b.Name == "Seg");
        var balancedSeg = VisualExtensions.GetVisualDescendants(balanced!).OfType<Border>().FirstOrDefault(b => b.Name == "Seg");
        Assert.NotNull(exactSeg);
        Assert.NotNull(balancedSeg);
        var settingsControlBg = Application.Current!.Resources.TryGetResource("ControlBg", settings.ActualThemeVariant, out var settingsCtrlRes)
            ? (settingsCtrlRes as ISolidColorBrush)?.Color
            : null;
        Assert.NotNull(settingsControlBg);
        Assert.Equal(Colors.Transparent, (exactSeg!.Background as ISolidColorBrush)?.Color);
        Assert.Equal(settingsControlBg, (balancedSeg!.Background as ISolidColorBrush)?.Color);
        settings.Close();
    }

    [AvaloniaFact]
    public void GlossaryRuleRowAlignsHeights()
    {
        using var services = AppServices.Create();
        var settings = services.GetRequiredService<SettingsWindow>();
        settings.Show();
        Pump(10);
        var tabs = VisualExtensions.GetVisualDescendants(settings).OfType<TabControl>().FirstOrDefault();
        Assert.NotNull(tabs);
        var glossaryTab = settings.FindControl<TabItem>("GlossaryTab");
        Assert.NotNull(glossaryTab);
        tabs!.SelectedItem = glossaryTab;
        Pump(10);

        var page = settings.FindControl<Hakata.Views.Settings.GlossaryPage>("GlossaryPageView");
        Assert.NotNull(page);
        var src = page!.FindControl<TextBox>("SourceTermBox");
        var kind = page.FindControl<SearchablePicker>("KindBox");
        var dst = page.FindControl<TextBox>("TargetTermBox");
        var kindBtn = VisualExtensions.GetVisualDescendants(kind!).OfType<Button>().FirstOrDefault();
        Assert.NotNull(src);
        Assert.NotNull(kind);
        Assert.NotNull(dst);
        Assert.NotNull(kindBtn);

        Assert.True(
            Math.Abs(src!.Bounds.Height - kindBtn!.Bounds.Height) < 0.5 &&
            Math.Abs(dst!.Bounds.Height - kindBtn.Bounds.Height) < 0.5,
            $"Heights differ: src={src.Bounds.Height}, kind={kind!.Bounds.Height}, kindBtn={kindBtn.Bounds.Height}, dst={dst.Bounds.Height}");
        settings.Close();
    }

    [AvaloniaFact]
    public void OptionsPanelVariantAAndResetWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);

            var bar = main.FindControl<Hakata.Views.Main.TranslationOptionsBar>("OptionsBarView");
            Assert.NotNull(bar);

            var optionsPanel = bar!.FindControl<Border>("OptionsPanel");
            var optionsToggle = bar.FindControl<ToggleButton>("OptionsToggle");
            var activeBadge = bar.FindControl<ChipBadge>("ActiveOptionsBadge");
            var presetBox = bar.FindControl<SearchablePicker>("PresetBox");
            var savePresetBtn = bar.FindControl<IconButton>("SavePresetButton");
            var clearPresetBtn = bar.FindControl<IconButton>("ClearPresetButton");
            var deletePresetBtn = bar.FindControl<IconButton>("DeletePresetButton");
            var restorePresetBtn = bar.FindControl<IconButton>("RestorePresetButton");
            var resetBtn = bar.FindControl<IconButton>("ResetOptionsButton");
            var speakerBox = bar.FindControl<SearchablePicker>("SpeakerBox");
            var addresseeBox = bar.FindControl<SearchablePicker>("AddresseeBox");
            var contextBox = bar.FindControl<TextBox>("ContextBox");
            var clearContextBtn = bar.FindControl<IconButton>("ClearContextButton");

            Assert.NotNull(optionsPanel);
            Assert.NotNull(optionsToggle);
            Assert.NotNull(activeBadge);
            Assert.NotNull(presetBox);
            Assert.NotNull(savePresetBtn);
            Assert.NotNull(clearPresetBtn);
            Assert.NotNull(deletePresetBtn);
            Assert.NotNull(restorePresetBtn);
            Assert.NotNull(resetBtn);
            Assert.NotNull(speakerBox);
            Assert.NotNull(addresseeBox);
            Assert.NotNull(contextBox);
            Assert.NotNull(clearContextBtn);

            // Initially collapsed and all defaults: badge and reset are hidden; speaker/addressee muted.
            Assert.False(optionsPanel!.IsVisible);
            Assert.False(activeBadge!.IsVisible);
            Assert.False(resetBtn!.IsVisible);
            Assert.Contains("muted", speakerBox!.Classes);
            Assert.Contains("muted", addresseeBox!.Classes);
            Assert.Equal(0, main.ViewModel.ActiveOptionsCount);

            // Expand OptionsPanel and verify neutral tracks, default vs override segmented pills, and clear-context button.
            main.ViewModel.Chrome.OptionsVisible = true;
            Pump(8);
            Assert.True(optionsPanel.IsVisible);
            Assert.False(clearContextBtn!.IsVisible);

            var tracks = VisualExtensions.GetVisualDescendants(optionsPanel)
                .OfType<Border>()
                .Where(b => b.Classes.Contains("segTrack"))
                .ToList();
            Assert.Equal(3, tracks.Count);
            var controlBg = Application.Current!.Resources.TryGetResource("ControlBg", main.ActualThemeVariant, out var ctrlRes)
                ? (ctrlRes as ISolidColorBrush)?.Color : null;
            Assert.NotNull(controlBg);
            Assert.All(tracks, t => Assert.Equal(controlBg, (t.Background as ISolidColorBrush)?.Color));

            var radios = VisualExtensions.GetVisualDescendants(optionsPanel).OfType<RadioButton>().ToList();
            var defaultFormality = radios.First(r => Equals(r.Content, "Default"));
            var formalFormality = radios.First(r => Equals(r.Content, "Formal"));
            var defaultSeg = VisualExtensions.GetVisualDescendants(defaultFormality).OfType<Border>().First(b => b.Name == "Seg");
            var formalSeg = VisualExtensions.GetVisualDescendants(formalFormality).OfType<Border>().First(b => b.Name == "Seg");

            var accent = Application.Current.Resources.TryGetResource("Accent", main.ActualThemeVariant, out var accentRes)
                ? (accentRes as ISolidColorBrush)?.Color : null;
            Assert.NotNull(accent);

            Assert.Equal(accent, (defaultSeg.Background as ISolidColorBrush)?.Color);
            Assert.Equal(Colors.Transparent, (formalSeg.Background as ISolidColorBrush)?.Color);

            // Switch Formality to Formal, Speaker to female, and set Context.
            main.ViewModel.Chrome.SetFormalityCommand.Execute("1");
            main.ViewModel.Chrome.SpeakerIndex = 2;
            main.ViewModel.Presets.Context = "Business email";
            Pump(8);

            Assert.Equal(accent, (formalSeg.Background as ISolidColorBrush)?.Color);
            Assert.Equal(Colors.Transparent, (defaultSeg.Background as ISolidColorBrush)?.Color);
            Assert.DoesNotContain("muted", speakerBox.Classes);
            Assert.Contains("muted", addresseeBox.Classes);
            Assert.True(clearContextBtn.IsVisible);
            Assert.True(resetBtn.IsVisible);
            Assert.Equal(3, main.ViewModel.ActiveOptionsCount);

            // Collapse panel: collapsed indicator badge shows "3".
            main.ViewModel.Chrome.OptionsVisible = false;
            Pump(6);
            Assert.True(activeBadge.IsVisible);
            Assert.Equal("3", activeBadge.Text);

            // Expand again, clear context with ClearContextCommand, then Reset all options.
            main.ViewModel.Chrome.OptionsVisible = true;
            Pump(6);
            Assert.False(activeBadge.IsVisible);

            main.ViewModel.Presets.ClearContextCommand.Execute(null);
            Pump(4);
            Assert.Equal("", main.ViewModel.Presets.Context);
            Assert.False(clearContextBtn.IsVisible);
            Assert.Equal(2, main.ViewModel.ActiveOptionsCount);

            main.ViewModel.ResetOptionsCommand.Execute(null);
            Pump(6);
            Assert.Equal(0, main.ViewModel.ActiveOptionsCount);
            Assert.False(main.ViewModel.HasActiveOptions);
            Assert.False(resetBtn.IsVisible);
            Assert.Contains("muted", speakerBox.Classes);
            Assert.Equal(accent, (defaultSeg.Background as ISolidColorBrush)?.Color);

            main.Close();
        });
    }

    [AvaloniaFact]
    public void MainWindowQualityTiersSwitchAndUpdateHeader()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Mutate(s =>
            {
                s.Providers.Add(new ProviderConfig
                {
                    Name = "p",
                    BaseUrl = "https://example.invalid/v1",
                    Model = "model-default",
                });
                s.BasicModel = "model-basic";
                s.BestModel = "model-best";
                s.Tier = QualityTier.Standard;
            });

            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var bar = main.FindControl<Hakata.Views.Main.TranslationOptionsBar>("OptionsBarView")!;
                var basic = bar.FindControl<ToggleButton>("BasicTier")!;
                var standard = bar.FindControl<ToggleButton>("StandardTier")!;
                var best = bar.FindControl<ToggleButton>("BestTier")!;

                static void ClickCommandButton(Button btn)
                {
                    Assert.NotNull(btn.Command);
                    Assert.True(btn.Command!.CanExecute(btn.CommandParameter));
                    btn.Command.Execute(btn.CommandParameter);
                }

                Assert.Equal(QualityTier.Standard, main.ViewModel.Chrome.Tier);
                Assert.True(standard.IsChecked);
                Assert.Equal("model-default", main.ViewModel.ModelName);

                ClickCommandButton(basic);
                Pump(6);
                Assert.Equal(QualityTier.Basic, main.ViewModel.Chrome.Tier);
                Assert.True(basic.IsChecked);
                Assert.False(standard.IsChecked);
                Assert.False(best.IsChecked);
                Assert.Equal("model-basic", main.ViewModel.ModelName);

                // Clicking the already-active tier toggle must keep it checked.
                ClickCommandButton(basic);
                Pump(6);
                Assert.Equal(QualityTier.Basic, main.ViewModel.Chrome.Tier);
                Assert.True(basic.IsChecked);

                ClickCommandButton(best);
                Pump(6);
                Assert.Equal(QualityTier.Best, main.ViewModel.Chrome.Tier);
                Assert.True(best.IsChecked);
                Assert.False(basic.IsChecked);
                Assert.Equal("model-best", main.ViewModel.ModelName);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [AvaloniaFact]
    public void MainHeaderModelFlyoutSwitchesModelPerTierAndResetsToDefault()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Mutate(s =>
            {
                s.Providers.Add(new ProviderConfig
                {
                    Name = "p",
                    BaseUrl = "https://example.invalid/v1",
                    Model = "model-a",
                    ExtraModels = ["model-b", "model-c"],
                });
                s.Providers.Add(new ProviderConfig
                {
                    Name = "p2",
                    BaseUrl = "https://other.invalid/v1",
                    Model = "other-model",
                });
                s.Tier = QualityTier.Best;
            });

            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var header = main.FindControl<Hakata.Views.Main.MainHeader>("HeaderView")!;
                var bar = main.FindControl<Hakata.Views.Main.TranslationOptionsBar>("OptionsBarView")!;
                var modelButton = header.FindControl<Button>("ModelButton")!;
                var flyout = Assert.IsType<Flyout>(modelButton.Flyout);
                var flyoutContent = Assert.IsAssignableFrom<Control>(flyout.Content);

                static List<Button> ModelRows(Control content) =>
                    VisualExtensions.GetVisualDescendants(content)
                        .OfType<Button>()
                        .Where(b => b.Classes.Contains("menuRow") && b.CommandParameter is ModelChoice)
                        .ToList();

                // Open model menu: lists models from all configured providers.
                modelButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                flyout.ShowAt(modelButton);
                Pump(8);

                Assert.Equal("Model for this translation", main.ViewModel.ModelMenu.ModelMenuTitle);
                var rows = ModelRows(flyoutContent);
                Assert.Equal(4, rows.Count);
                Assert.True(main.ViewModel.ModelMenu.ModelChoices[0].IsCurrent);

                // Pick a model from another provider as a session override without mutating Settings.
                rows[3].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(8);

                Assert.False(flyout.IsOpen);
                Assert.True(main.ViewModel.ModelMenu.HasOverride);
                Assert.Equal("other-model", main.ViewModel.ModelName);
                Assert.Equal("p2", main.ViewModel.ModelMenu.ActiveRoute.Provider);
                Assert.False(main.ViewModel.Chrome.IsBestTier);
                Assert.Equal("", settingsService.Settings.BestModel);
                Assert.Equal("", SettingsService.Load().BestModel);

                // Re-open: picked cross-provider model is marked current.
                modelButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                flyout.ShowAt(modelButton);
                Pump(8);
                Assert.Equal("other-model", main.ViewModel.ModelMenu.ModelChoices.Single(c => c.IsCurrent).Id);

                // Pick model-b on provider p.
                rows = ModelRows(flyoutContent);
                rows[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(8);
                Assert.Equal("model-b", main.ViewModel.ModelName);
                Assert.Equal("", settingsService.Settings.BestModel);

                // Clicking any tier pill clears the session override and restores the tier's configured model.
                var basicTier = bar.FindControl<ToggleButton>("BasicTier")!;
                basicTier.Command!.Execute(basicTier.CommandParameter);
                Pump(6);
                Assert.False(main.ViewModel.ModelMenu.HasOverride);
                Assert.True(main.ViewModel.Chrome.IsBasicTier);
                Assert.Equal("model-a", main.ViewModel.ModelName);
                Assert.Equal("", settingsService.Settings.BasicModel);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [AvaloniaFact]
    public void MainHeaderProfileFlyoutAndChromeButtonsWork()
    {
        WithTempHome(_ =>
        {
            var savedOverride = AppSettings.DirOverride;
            var baseDir = Profiles.BaseDir;
            Profiles.List(baseDir);
            AppSettings.DirOverride = Profiles.DirOf(baseDir, Profiles.DefaultName);
            using var services = AppServices.Create();
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var header = main.FindControl<Hakata.Views.Main.MainHeader>("HeaderView")!;
                var profileButton = header.FindControl<Button>("ProfileButton")!;
                var flyout = Assert.IsType<Flyout>(profileButton.Flyout);
                var menuList = header.FindControl<ItemsControl>("ProfileMenuList")!;

                profileButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                flyout.ShowAt(profileButton);
                Pump(8);

                var choices = Assert.IsAssignableFrom<IReadOnlyList<ProfileMenuChoice>>(menuList.ItemsSource);
                Assert.Contains(choices, c => c.IsCurrent);

                var profileRows = VisualExtensions.GetVisualDescendants((Control)flyout.Content!)
                    .OfType<Button>()
                    .Where(b => b.Classes.Contains("menuRow") && b.CommandParameter is ProfileMenuChoice)
                    .ToList();
                Assert.NotEmpty(profileRows);
                profileRows[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(6);
                Assert.False(flyout.IsOpen);

                var requestedProfiles = false;
                header.ProfilesSettingsRequested += (_, _) => requestedProfiles = true;
                profileButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                flyout.ShowAt(profileButton);
                Pump(8);

                var manageBtn = VisualExtensions.GetVisualDescendants((Control)flyout.Content!)
                    .OfType<Button>()
                    .First(b => Equals(b.Content, "Manage profiles…"));
                manageBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Pump(6);
                Assert.False(flyout.IsOpen);
                Assert.True(requestedProfiles);

                // Sidebar toggle and theme cycle buttons
                var sidebarToggle = header.FindControl<IconButton>("SidebarToggle")!;
                var wasVisible = main.ViewModel.Chrome.SidebarVisible;
                sidebarToggle.Command!.Execute(sidebarToggle.CommandParameter);
                Pump(6);
                Assert.Equal(!wasVisible, main.ViewModel.Chrome.SidebarVisible);

                var themeButton = header.FindControl<IconButton>("ThemeButton")!;
                var t0 = main.ViewModel.Chrome.Theme;
                themeButton.Command!.Execute(themeButton.CommandParameter);
                Pump(4);
                var t1 = main.ViewModel.Chrome.Theme;
                themeButton.Command!.Execute(themeButton.CommandParameter);
                Pump(4);
                var t2 = main.ViewModel.Chrome.Theme;
                Assert.NotEqual(t0, t1);
                Assert.NotEqual(t1, t2);
            }
            finally
            {
                main.Close();
                AppSettings.DirOverride = savedOverride;
            }
        });
    }

    [AvaloniaFact]
    public void QuickTranslateQualityTiersSwitchCleanly()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            quick.Show();
            Pump(10);
            try
            {
                var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
                var tiers = VisualExtensions.GetVisualDescendants(quick)
                    .OfType<ToggleButton>()
                    .Where(b => b.Classes.Contains("seg"))
                    .ToList();
                var basic = tiers.First(b => Equals(b.Content, "Basic"));
                var standard = tiers.First(b => Equals(b.Content, "Standard"));
                var best = tiers.First(b => Equals(b.Content, "Best"));

                static void ClickCommandButton(Button btn)
                {
                    Assert.NotNull(btn.Command);
                    Assert.True(btn.Command!.CanExecute(btn.CommandParameter));
                    btn.Command.Execute(btn.CommandParameter);
                }

                ClickCommandButton(best);
                Pump(6);
                Assert.Equal(QualityTier.Best, vm.Tier);
                Assert.True(best.IsChecked);
                Assert.False(standard.IsChecked);

                // Clicking the already-active tier must keep it checked.
                ClickCommandButton(best);
                Pump(6);
                Assert.Equal(QualityTier.Best, vm.Tier);
                Assert.True(best.IsChecked);

                ClickCommandButton(basic);
                Pump(6);
                Assert.Equal(QualityTier.Basic, vm.Tier);
                Assert.True(basic.IsChecked);
                Assert.False(best.IsChecked);
            }
            finally
            {
                quick.Close();
            }
        });
    }

    sealed class FailingClipboardKeyboardHost : TranslateViewModel.IKeyboardHost
    {
        public void FocusInput() { }
        public System.Threading.Tasks.Task OpenSettingsAsync() => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task<string?> GetClipboardTextAsync() => System.Threading.Tasks.Task.FromResult<string?>(null);
        public System.Threading.Tasks.Task<bool> SetClipboardTextAsync(string text) => System.Threading.Tasks.Task.FromResult(false);
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task CopyFailureReportsErrorInsteadOfCopied()
    {
        using var services = AppServices.Create();
        var vm = services.GetRequiredService<TranslateViewModel>();
        vm.KeyboardHost = new FailingClipboardKeyboardHost();
        vm.OutputText = "bonjour";

        await vm.CopyOutputAsync();

        Assert.True(vm.IsError);
        Assert.Equal(Loc.T("VM_Translate_CopyFailed"), vm.Status);
        Assert.NotEqual(Loc.T("VM_Translate_Copied"), vm.Status);
    }

    [AvaloniaFact]
    public void PickerListAltGrModifiersDoNotTriggerShortcuts()
    {
        var list = new PickerList
        {
            ShowSearch = true,
            Items =
            [
                new PickerRow("pl", "Polish", HasRowAction: true),
                new PickerRow("es", "Spanish", HasRowAction: true),
            ],
        };
        var win = new Window { Content = list, Width = 320, Height = 360 };
        win.Show();
        try
        {
            Pump(4);
            var actionCount = 0;
            list.RowActionInvoked += (_, _) => actionCount++;

            var searchBox = VisualExtensions.GetVisualDescendants(list).OfType<TextBox>().First();
            searchBox.Text = "pol";

            // AltGr emits Control | Alt on Windows European layouts.
            var altGr = KeyModifiers.Control | KeyModifiers.Alt;
            foreach (var key in new[] { Key.S, Key.D, Key.C, Key.L })
            {
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = altGr,
                    Source = searchBox,
                };
                searchBox.RaiseEvent(args);
                Assert.False(args.Handled, $"AltGr+{key} must not be swallowed as a picker shortcut");
            }

            Assert.Equal(0, actionCount);
            Assert.Equal("pol", searchBox.Text);

            // Clean Ctrl+L still clears the search box, and clean Alt+S still invokes row action.
            var clearArgs = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.L,
                KeyModifiers = ShortcutPlatform.PrimaryModifier,
                Source = searchBox,
            };
            searchBox.RaiseEvent(clearArgs);
            Assert.True(clearArgs.Handled);
            Assert.Equal("", searchBox.Text);

            var starArgs = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.S,
                KeyModifiers = KeyModifiers.Alt,
                Source = searchBox,
            };
            searchBox.RaiseEvent(starArgs);
            Assert.True(starArgs.Handled);
            Assert.Equal(1, actionCount);
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void PickerWidthMeasurerGivesCjkGreaterWidthThanAscii()
    {
        var typeface = new Typeface("Segoe UI");
        var asciiWidth = PickerWidthMeasurer.MeasureLongestWidth(new[] { "aaaa", "bbbb" }, typeface, Brushes.Black);
        var cjkWidth = PickerWidthMeasurer.MeasureLongestWidth(new[] { "日本語表示" }, typeface, Brushes.Black);
        Assert.True(cjkWidth >= asciiWidth);

        var method = typeof(PickerWidthMeasurer).GetMethod("EstimateWidthScore",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        var asciiScore = (double)method!.Invoke(null, ["abcd"])!;
        var cjkScore = (double)method.Invoke(null, ["日本語訳"])!;
        Assert.True(cjkScore > asciiScore);
    }

    [AvaloniaFact]
    public void SearchablePickerEmptyLanguagePickerStaysClosedAndDropDownClosedFocusWins()
    {
        var picker = new LanguagePicker { ItemsSource = Array.Empty<LangItem>() };
        var target = new Button { Content = "FocusTarget" };
        var panel = new StackPanel { Children = { picker, target } };
        var win = new Window { Content = panel, Width = 320, Height = 200 };
        win.Show();
        try
        {
            // Empty LanguagePicker must stay closed even though EmptyText is set for search filtering.
            picker.IsDropDownOpen = true;
            Assert.False(picker.IsDropDownOpen);

            // When DropDownClosed shifts focus (as QuickTranslateWindow does), picker must not steal it back.
            picker.ItemsSource = new[] { new LangItem("en", "English"), new LangItem("de", "German") };
            picker.DropDownClosed += (_, _) => target.Focus();
            picker.IsDropDownOpen = true;
            Pump(4);
            Assert.True(picker.IsDropDownOpen);

            var innerPicker = VisualExtensions.GetVisualDescendants(picker).OfType<SearchablePicker>().First();
            var closeMethod = typeof(SearchablePicker).GetMethod("CloseAndFocusTrigger",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(closeMethod);
            closeMethod!.Invoke(innerPicker, null);
            Pump(4);

            Assert.False(picker.IsDropDownOpen);
            Assert.True(target.IsFocused);
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void SelectableTextBlockMatchesTypographyHintAndSmallStyles()
    {
        var hintBlock = new SelectableTextBlock { Classes = { "hint" }, Text = "translit" };
        var smallBlock = new SelectableTextBlock { Classes = { "small" }, Text = "confirm" };
        var win = new Window { Content = new StackPanel { Children = { hintBlock, smallBlock } }, Width = 300, Height = 200 };
        win.Show();
        try
        {
            Pump(4);
            Assert.Equal(11, hintBlock.FontSize);
            Assert.Equal(TextWrapping.Wrap, hintBlock.TextWrapping);
            Assert.Equal(12, smallBlock.FontSize);
        }
        finally
        {
            win.Close();
        }
    }

    sealed class UiFlowUpdateInstaller : IUpdateInstaller
    {
        public bool IsAvailable { get; set; } = true;
        public bool CanStage { get; set; } = true;
        public bool HasPendingUpdate { get; set; }
        public string? PendingVersion { get; set; }
        public Func<IProgress<double>, System.Threading.CancellationToken, System.Threading.Tasks.Task<string?>>? OnDownloadAsync { get; set; }
        public Func<bool> OnWaitExit { get; set; } = () => true;
        public Func<UpdateOutcome> OnDiscard { get; set; } = () => UpdateOutcome.Succeeded;
        public int DownloadCalls { get; private set; }

        public System.Threading.Tasks.Task<string?> CheckAsync(System.Threading.CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.FromResult<string?>("9.9.9");

        public System.Threading.Tasks.Task<string?> DownloadAsync(IProgress<double> progress, System.Threading.CancellationToken cancellationToken = default)
        {
            DownloadCalls++;
            if (OnDownloadAsync is not null) return OnDownloadAsync(progress, cancellationToken);
            progress.Report(1.0);
            HasPendingUpdate = true;
            PendingVersion = "9.9.9";
            return System.Threading.Tasks.Task.FromResult<string?>("9.9.9");
        }

        public bool WaitExitThenApply() => OnWaitExit();
        public UpdateOutcome DiscardPending() => OnDiscard();
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task UpdaterWindowFlowNotesSanitizationOpenLinkDeduplicationAndDispose()
    {
        var meta = new AppMetadata();
        const string markdownNotes =
            "[Safe Docs](https://example.com/docs) "
            + "[Bad JS](javascript:alert(1)) "
            + "[Local](http://127.0.0.1/x) "
            + "[UserInfo](https://user@example.com/x) "
            + "<https://127.0.0.1/y> "
            + "<https://example.com/auto>";
        var release = new UpdateResponse("v9.9.9", "https://github.com/hakata-project/hakata/releases/tag/v9.9.9", markdownNotes);

        var installer = new UiFlowUpdateInstaller
        {
            OnDownloadAsync = (_, _) => System.Threading.Tasks.Task.FromResult<string?>(null),
        };
        var vm = new UpdateViewModel(release, meta, installer);
        var window = new UpdaterWindow(vm);
        window.Show();
        Pump(12);
        try
        {
            var downloadBtn = VisualExtensions.GetVisualDescendants(window)
                .OfType<IconButton>()
                .First(b => b.Command == vm.DownloadCommand);
            var restartBtn = VisualExtensions.GetVisualDescendants(window)
                .OfType<IconButton>()
                .First(b => b.Command == vm.RestartCommand);
            var ignoreBtn = VisualExtensions.GetVisualDescendants(window)
                .OfType<Button>()
                .First(b => b.Command == vm.IgnoreOrDiscardCommand);
            var progressBar = VisualExtensions.GetVisualDescendants(window)
                .OfType<ProgressBar>()
                .First();
            var stateBlock = window.FindControl<TextBlock>("StateTextBlock")!;
            var notesView = window.FindControl<ReleaseNotesView>("Notes")!;
            var notesBlock = Assert.IsType<SelectableTextBlock>(Assert.Single(notesView.Children));

            // 1. Initial Ready state.
            Assert.Equal(UpdateViewState.Ready, vm.State);
            Assert.True(downloadBtn.IsVisible);
            Assert.True(downloadBtn.IsEnabled);
            Assert.Equal(Loc.T("Updater_DownloadUpdate"), downloadBtn.Label);
            Assert.Equal(Loc.T("VM_Update_Ignore"), ignoreBtn.Content);

            // 2. The notes view renders HyperlinkButton only for safe fetchable links with matching FontSize and ToolTip.
            Assert.NotNull(notesBlock.Inlines);
            var links = notesBlock.Inlines!
                .OfType<Avalonia.Controls.Documents.InlineUIContainer>()
                .Select(c => c.Child)
                .OfType<HyperlinkButton>()
                .ToList();
            Assert.Equal(2, links.Count);
            Assert.All(links, l => Assert.Equal(notesBlock.FontSize, l.FontSize));
            Assert.Contains(links, l => Equals(l.Content, "Safe Docs") && Equals(ToolTip.GetTip(l), "https://example.com/docs"));
            Assert.Contains(links, l => Equals(l.Content, "https://example.com/auto") && Equals(ToolTip.GetTip(l), "https://example.com/auto"));

            var plainRunsText = string.Concat(notesBlock.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
            Assert.Contains("Bad JS", plainRunsText);
            Assert.Contains("Local", plainRunsText);
            Assert.Contains("UserInfo", plainRunsText);
            Assert.Contains("https://127.0.0.1/y", plainRunsText);

            // 3. OpenLinkAsync surfaces VM_Update_OpenLinkFailed on rejected links without throwing or opening ConfirmWindow.
            var openLinkAsync = typeof(ReleaseNotesView).GetMethod("OpenLinkAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(openLinkAsync);
            foreach (var badLink in new[] { "http://127.0.0.1/evil", "javascript:alert(1)", "https://user@example.com/x" })
            {
                vm.Status = "";
                await (System.Threading.Tasks.Task)openLinkAsync!.Invoke(notesView, [badLink])!;
                Pump(4);
                Assert.True(vm.HasStatus);
                Assert.Equal(Loc.T("VM_Update_OpenLinkFailed"), vm.Status);
            }

            // 4. DownloadFailed shows retry label + error state style, then retry transitions to Staged.
            await vm.DownloadCommand.ExecuteAsync(null);
            Pump(6);
            Assert.Equal(UpdateViewState.DownloadFailed, vm.State);
            Assert.Equal(Loc.T("Updater_RetryDownload"), downloadBtn.Label);
            Assert.Equal(Loc.T("Updater_RetryDownload"), Avalonia.Automation.AutomationProperties.GetName(downloadBtn));
            Assert.Contains("error", stateBlock.Classes);

            installer.OnDownloadAsync = null;
            await vm.DownloadCommand.ExecuteAsync(null);
            Pump(6);
            Assert.Equal(UpdateViewState.Staged, vm.State);
            Assert.Equal(100, progressBar.Value);
            Assert.True(restartBtn.IsVisible);
            Assert.Equal(Loc.T("VM_Update_DiscardDownload"), ignoreBtn.Content);

            // 5. RestartFailed clears stale Status and marks StateTextBlock as error.
            installer.OnWaitExit = () => false;
            await vm.RestartCommand.ExecuteAsync(null);
            Pump(6);
            Assert.False(vm.HasStatus);
            Assert.Equal(UpdateViewState.RestartFailed, vm.State);
            Assert.Contains("error", stateBlock.Classes);

            // 6. DiscardFailed keeps window open, then Discard Succeeded closes window.
            installer.OnDiscard = () => UpdateOutcome.Failed;
            vm.IgnoreOrDiscardCommand.Execute(null);
            Pump(6);
            Assert.Equal(UpdateViewState.DiscardFailed, vm.State);
            Assert.True(window.IsVisible);

            installer.OnDiscard = () => UpdateOutcome.Succeeded;
            vm.IgnoreOrDiscardCommand.Execute(null);
            Pump(6);
            Assert.False(window.IsVisible);
        }
        finally
        {
            if (window.IsVisible) window.Close();
        }

        // 7. UpdaterWindow.ShowFor activates existing visible UpdaterWindow instead of stacking duplicates.
        var owner = new Window { Width = 400, Height = 300 };
        owner.Show();
        Pump(6);
        try
        {
            UpdaterWindow.ShowFor(owner, release, meta);
            Pump(8);
            Assert.Single(owner.OwnedWindows.OfType<UpdaterWindow>());

            UpdaterWindow.ShowFor(owner, new UpdateResponse("v9.9.10", release.Url, "more"), meta);
            Pump(8);
            Assert.Single(owner.OwnedWindows.OfType<UpdaterWindow>());
        }
        finally
        {
            foreach (var owned in owner.OwnedWindows.ToList())
                owned.Close();
            owner.Close();
        }

        // 8. Closing UpdaterWindow cancels and disposes UpdateViewModel.
        var dlStarted = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        System.Threading.CancellationToken capturedCt = default;
        var closeInstaller = new UiFlowUpdateInstaller
        {
            OnDownloadAsync = async (_, ct) =>
            {
                capturedCt = ct;
                dlStarted.TrySetResult();
                await System.Threading.Tasks.Task.Delay(System.Threading.Timeout.Infinite, ct);
                return "9.9.9";
            },
        };
        var closeVm = new UpdateViewModel(release, meta, closeInstaller);
        var closeWin = new UpdaterWindow(closeVm);
        closeWin.Show();
        Pump(6);
        var dlTask = closeVm.DownloadCommand.ExecuteAsync(null);
        await WithTimeout(dlStarted.Task, "updater window download started");
        closeWin.Close();
        Pump(6);
        Assert.True(capturedCt.IsCancellationRequested);
        await WithTimeout(dlTask, "updater window closed stopped download");
        var callsAfterClose = closeInstaller.DownloadCalls;
        await closeVm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(callsAfterClose, closeInstaller.DownloadCalls);
    }
}
