using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Hakata.Infrastructure;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

public partial class PresetsPage : UserControl
{
    SettingsViewModel? rootVm;
    Window? owner;

    public PresetsPage()
    {
        InitializeComponent();
    }

    public TextBox PresetNameBox => NewPresetNameBox;

    public void Initialize(SettingsViewModel rootViewModel, Window ownerWindow)
    {
        rootVm = rootViewModel;
        owner = ownerWindow;
    }

    async void OnPresetsExport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        await SafeUi.Guard(async () =>
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export presets",
                SuggestedFileName = "hakata-presets.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("Presets") { Patterns = ["*.json"] }]
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(rootVm.Presets.ToJson());
            rootVm.Say($"Saved {file.Name}", error: false);
        });
    }

    async void OnPresetsImport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        await SafeUi.Guard(async () =>
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import presets",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Presets") { Patterns = ["*.json"] }]
            });
            var file = files.FirstOrDefault();
            if (file is null) return;
            var localPath = file.TryGetLocalPath();
            string text;
            if (localPath is not null)
            {
                text = await StoreFile.ReadAllTextCappedAsync(localPath, PresetTransfer.MaxImportBytes, rejectSymlinks: true);
            }
            else
            {
                await using var stream = await file.OpenReadAsync();
                text = await StoreFile.ReadAllTextCappedAsync(stream, PresetTransfer.MaxImportBytes);
            }
            var added = rootVm.Presets.MergeJson(text);
            rootVm.Say(added > 0 ? $"Added {added} preset{(added == 1 ? "" : "s")}" : "No new presets in that file", error: false);
        });
    }
}
