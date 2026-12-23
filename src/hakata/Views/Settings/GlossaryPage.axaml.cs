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

public partial class GlossaryPage : UserControl
{
    SettingsViewModel? rootVm;
    Window? owner;

    public GlossaryPage()
    {
        InitializeComponent();
        SourceTermBox.KeyDown += OnTermKeyDown;
        TargetTermBox.KeyDown += OnTermKeyDown;
    }

    void OnTermKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (DataContext is not GlossaryViewModel glossary) return;
        if (glossary.SelectedEntry is not null)
        {
            if (glossary.UpdateEntryCommand.CanExecute(null))
                glossary.UpdateEntryCommand.Execute(null);
        }
        else if (glossary.AddEntryCommand.CanExecute(null))
        {
            glossary.AddEntryCommand.Execute(null);
        }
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

    async void OnGlossaryExport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        var storage = owner.StorageProvider;
        try
        {
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("Settings_Glossary_Export_DialogTitle"),
                SuggestedFileName = "hakata-glossary.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType(Loc.T("Settings_Glossary_FileType")) { Patterns = ["*.json"] }]
            });
            if (file is null || rootVm is not { } vm) return;
            var json = vm.Glossary.ToJson();
            await using var stream = await file.OpenWriteAsync();
            await WriteExportAsync(stream, json);
            rootVm?.Say(Loc.T("Settings_Glossary_Export_Saved", file.Name), error: false);
        }
        catch (Exception ex)
        {
            Log.Error("glossary export failed", ex);
            rootVm?.Say(Loc.T("Settings_Glossary_Export_Error", ex.Message));
        }
    }

    async void OnGlossaryImport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        var storage = owner.StorageProvider;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.T("Settings_Glossary_Import_DialogTitle"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Loc.T("Settings_Glossary_FileType")) { Patterns = ["*.json"] }]
            });
            var file = files.FirstOrDefault();
            if (file is null || rootVm is null) return;
            var localPath = file.TryGetLocalPath();
            string text;
            if (localPath is not null)
            {
                text = await StoreFile.ReadAllTextCappedAsync(localPath, GlossaryTransfer.MaxImportBytes, rejectSymlinks: true);
            }
            else
            {
                await using var stream = await file.OpenReadAsync();
                text = await StoreFile.ReadAllTextCappedAsync(stream, GlossaryTransfer.MaxImportBytes);
            }
            if (rootVm is not { } vm) return;
            ApplyImportedText(vm, text);
        }
        catch (JsonException)
        {
            rootVm?.Say(Loc.T("Settings_Glossary_Import_InvalidJson"));
        }
        catch (Exception ex)
        {
            Log.Error("glossary import failed", ex);
            rootVm?.Say(Loc.T("Settings_Glossary_Import_Error", ex.Message));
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
            vm.Say(Loc.T("Settings_Glossary_Import_Empty"));
            return;
        }
        using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 }))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                vm.Say(Loc.T("Settings_Glossary_Import_ExpectedArray"));
                return;
            }
        }
        var added = vm.Glossary.MergeJson(text);
        vm.Say(
            added > 0
                ? Loc.T(added == 1 ? "Settings_Glossary_Import_AddedOne" : "Settings_Glossary_Import_AddedMany", added)
                : Loc.T("Settings_Glossary_Import_NoNew"),
            error: false);
    }
}
