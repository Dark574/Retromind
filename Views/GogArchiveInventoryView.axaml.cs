using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Retromind.Resources;

namespace Retromind.Views;

public partial class GogArchiveInventoryView : Window
{
    public GogArchiveInventoryView() => InitializeComponent();

    internal async Task<string?> ChooseFolderAsync()
    {
        if (!StorageProvider.CanPickFolder)
            return null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = DownloadStrings.Archive,
            AllowMultiple = false
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }
}
