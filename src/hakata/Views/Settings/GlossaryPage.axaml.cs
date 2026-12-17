using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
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
    }

    public TextBox SourceBox => SourceTermBox;
    public TextBox TargetBox => TargetTermBox;

    public void Initialize(SettingsViewModel rootViewModel, Window ownerWindow)
    {
        rootVm = rootViewModel;
        owner = ownerWindow;
    }

    async void OnGlossaryExport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        try
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export glossary",
                SuggestedFileName = "hakata-glossary.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("Glossary") { Patterns = ["*.json"] }]
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(rootVm.Glossary.ToJson());
            rootVm.Say($"Saved {file.Name}", error: false);
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            rootVm.Say($"Could not export glossary: {ex.Message}");
        }
    }

    async void OnGlossaryImport(object? sender, RoutedEventArgs e)
    {
        if (rootVm is null || owner is null) return;
        try
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import glossary",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Glossary") { Patterns = ["*.json"] }]
            });
            var file = files.FirstOrDefault();
            if (file is null) return;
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
            if (string.IsNullOrWhiteSpace(text))
            {
                rootVm.Say("Could not import glossary: file is empty.");
                return;
            }
            using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 }))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    rootVm.Say("Could not import glossary: expected a JSON array.");
                    return;
                }
            }
            var added = rootVm.Glossary.MergeJson(text);
            rootVm.Say(added > 0 ? $"Added {added} rule{(added == 1 ? "" : "s")}" : "No new rules in that file", error: false);
        }
        catch (JsonException)
        {
            rootVm.Say("Could not import glossary: invalid JSON file.");
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            rootVm.Say($"Could not import glossary: {ex.Message}");
        }
    }
}
