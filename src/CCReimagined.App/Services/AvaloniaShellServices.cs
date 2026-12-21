using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace CCReimagined.App.Services;

/// <summary>Implements the shell services against a real window's clipboard and storage provider.</summary>
public sealed class AvaloniaShellServices : IShellServices
{
    private readonly TopLevel _topLevel;

    public AvaloniaShellServices(TopLevel topLevel) => _topLevel = topLevel;

    public async Task CopyToClipboardAsync(string text)
    {
        if (_topLevel.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    public async Task<string?> SaveTextFileAsync(string suggestedFileName, string content)
    {
        // The suggested name says what's being saved: a generated class or a SQL script.
        var isSql = suggestedFileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

        var file = await _topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = isSql ? "Save SQL script" : "Save generated class",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = isSql ? "sql" : "cs",
            FileTypeChoices =
            [
                isSql
                    ? new FilePickerFileType("SQL script") { Patterns = ["*.sql"] }
                    : new FilePickerFileType("C# source") { Patterns = ["*.cs"] },
                FilePickerFileTypes.All,
            ],
        });

        if (file is null)
            return null;

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content);

        return file.TryGetLocalPath() ?? file.Name;
    }

    public async Task<string?> PickDatabaseFileAsync(string? startingDirectory)
    {
        IStorageFolder? start = null;

        if (!string.IsNullOrWhiteSpace(startingDirectory) && Directory.Exists(startingDirectory))
            start = await _topLevel.StorageProvider.TryGetFolderFromPathAsync(startingDirectory);

        var files = await _topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open database file",
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter =
            [
                new FilePickerFileType("SQLite database")
                {
                    // SQLite imposes no extension, so the common ones plus a fallback to All.
                    Patterns = ["*.db", "*.db3", "*.sqlite", "*.sqlite3", "*.s3db"],
                },
                FilePickerFileTypes.All,
            ],
        });

        var file = files.Count > 0 ? files[0] : null;

        // A path is what the provider needs; a file the picker cannot express as one
        // (a remote or virtual location) is no use here.
        return file?.TryGetLocalPath();
    }

    public void Shutdown()
    {
        // Shutting the lifetime down closes every window and runs the normal exit path. Closing
        // just this window would do the same today, since it is the only one, but saying it
        // outright keeps that true if a second window is ever added.
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
            return;
        }

        (_topLevel as Window)?.Close();
    }
}
