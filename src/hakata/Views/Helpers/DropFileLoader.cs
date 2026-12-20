using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Hakata.Infrastructure;

namespace Hakata.Views;

/// <summary>Result of loading a dropped file into the source editor.</summary>
internal readonly record struct DropFileResult(string? Text, string? StatusMessage, bool IsError);

/// <summary>Loads dropped text files with symlink rejection, size capping, and localized errors.</summary>
internal static class DropFileLoader
{
    /// <summary>One MB of text is plenty for the source box (it warns past 20 000 chars); a bigger file is refused, not loaded.</summary>
    public const long MaxDropBytes = 1024 * 1024;

    public static async Task<DropFileResult?> LoadDroppedFileAsync(IStorageItem item)
    {
        if (item is IStorageFolder folder)
            return new DropFileResult(null, Loc.T("Main_DropFolderError", folder.Name), IsError: true);
        if (item is not IStorageFile file) return null;
        try
        {
            string text;
            var localPath = file.TryGetLocalPath();
            if (localPath is not null)
            {
                if (StoreFile.IsSymlinkOrHasSymlinkParent(localPath))
                    return new DropFileResult(null, Loc.T("Main_DropSymlinkError", file.Name), IsError: true);
                text = await StoreFile.ReadAllTextCappedAsync(localPath, MaxDropBytes, rejectSymlinks: true, allowReadWriteShare: true);
            }
            else
            {
                await using var stream = await file.OpenReadAsync();
                text = await StoreFile.ReadAllTextCappedAsync(stream, MaxDropBytes);
            }

            if (text.Length == 0)
                return new DropFileResult(null, Loc.T("Main_DropEmptyError", file.Name), IsError: false);

            if (text.IndexOf('\0') >= 0)
                return new DropFileResult(null, Loc.T("Main_DropBinaryError", file.Name), IsError: true);

            return new DropFileResult(text, null, IsError: false);
        }
        catch (InvalidDataException)
        {
            return new DropFileResult(null, Loc.T("Main_DropTooLargeError", file.Name), IsError: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return new DropFileResult(null, Loc.T("Main_DropReadError", file.Name), IsError: true);
        }
    }
}
