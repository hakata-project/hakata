using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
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
        NewPresetNameBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (DataContext is PresetsViewModel presets && presets.AddPresetCommand.CanExecute(null))
                presets.AddPresetCommand.Execute(null);
        };
    }

    public void Initialize(SettingsViewModel rootViewModel, Window ownerWindow)
    {
        rootVm = rootViewModel;
        owner = ownerWindow;
    }

    internal void Clear()
    {
        rootVm = null;
        owner = null;
    }

    async void OnPresetsExport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        var storage = owner.StorageProvider;
        try
        {
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("Settings_Presets_Export_DialogTitle"),
                SuggestedFileName = "hakata-presets.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType(Loc.T("Settings_Presets_FileType")) { Patterns = ["*.json"] }]
            });
            if (file is null || rootVm is not { } vm) return;
            var json = vm.Presets.ToJson();
            await using var stream = await file.OpenWriteAsync();
            await WriteExportAsync(stream, json);
            rootVm?.Say(Loc.T("Settings_Presets_Export_Saved", file.Name), error: false);
        }
        catch (Exception ex)
        {
            Log.Error("preset export failed", ex);
            rootVm?.Say(Loc.T("Settings_Presets_Export_Error", ex.Message));
        }
    }

    async void OnPresetsImport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        var storage = owner.StorageProvider;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.T("Settings_Presets_Import_DialogTitle"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Loc.T("Settings_Presets_FileType")) { Patterns = ["*.json"] }]
            });
            var file = files.FirstOrDefault();
            if (file is null || rootVm is null) return;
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
            if (rootVm is not { } vm) return;
            ApplyImportedText(vm, text);
        }
        catch (JsonException)
        {
            rootVm?.Say(Loc.T("Settings_Presets_Import_InvalidJson"));
        }
        catch (Exception ex)
        {
            Log.Error("preset import failed", ex);
            rootVm?.Say(Loc.T("Settings_Presets_Import_Error", ex.Message));
        }
    }

    internal static async Task WriteExportAsync(Stream stream, string json)
    {
        if (stream.CanSeek)
        {
            stream.SetLength(0);
            stream.Position = 0;
        }
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteAsync(json);
        await writer.FlushAsync();
    }

    internal static void ApplyImportedText(SettingsViewModel vm, string text)
    {
        text = text.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text))
        {
            vm.Say(Loc.T("Settings_Presets_Import_Empty"));
            return;
        }
        using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 }))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                vm.Say(Loc.T("Settings_Presets_Import_ExpectedArray"));
                return;
            }
        }
        var added = vm.Presets.MergeJson(text);
        vm.Say(
            added > 0
                ? Loc.T(added == 1 ? "Settings_Presets_Import_AddedOne" : "Settings_Presets_Import_AddedMany", added)
                : Loc.T("Settings_Presets_Import_NoNew"),
            error: false);
    }
}
