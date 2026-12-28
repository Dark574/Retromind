using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private static ShelfLibraryEdit ItemPackagingEdit(IEnumerable<MediaItem> items, ShelfPackagingPatch patch)
    {
        var changes = new Dictionary<MediaItem, ShelfPackaging?>();
        foreach (var item in items)
        {
            var packaging = patch.ApplyTo(item.ShelfPackaging);
            if (packaging != item.ShelfPackaging)
                changes[item] = packaging;
        }
        return new(changes);
    }

    private async Task<bool> CommitShelfEditAsync(Window owner, Func<ShelfLibraryEdit> createEdit)
    {
        try
        {
            if (!_metadataBackups.RequiresRestart && await _libraryTracker.CommitShelfEditAsync(createEdit))
                return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                                      System.Text.Json.JsonException or NotSupportedException or OperationCanceledException)
        {
            await ShowInfoDialog(owner, ShelfStrings.Text("PackagingSaveFailed") + "\n\n" + ex.Message);
            return false;
        }
        await ShowInfoDialog(owner, ShelfStrings.Text("PackagingSaveFailed"));
        return false;
    }
}
