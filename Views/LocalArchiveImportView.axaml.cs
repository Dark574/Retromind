using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Retromind.Resources;
using Retromind.Services.LocalArchive;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class LocalArchiveImportView : Window
{
    public LocalArchiveImportView() => InitializeComponent();

    internal async Task OpenAsync(Window owner, LocalArchiveStore store,
        Func<string, CancellationToken, Task<bool>> openFolder)
    {
        var model = new LocalArchiveImportViewModel(store, PickAsync, openFolder);
        DataContext = model;
        Opened += OnOpened;
        Closing += OnClosing;
        try { await ShowDialog(owner); }
        finally
        {
            Opened -= OnOpened;
            Closing -= OnClosing;
            model.Refresh.Cancel();
            model.SelectInstaller.Cancel();
            model.SelectParts.Cancel();
            model.OpenFolder.Cancel();
        }

        void OnOpened(object? sender, EventArgs args) => model.Refresh.Execute(null);
        void OnClosing(object? sender, WindowClosingEventArgs args)
        {
            if (!model.Import.IsRunning)
                return;
            args.Cancel = true;
            model.Import.Cancel();
        }

        async Task<string[]> PickAsync(bool multiple)
        {
            var suggested = await StorageProvider.TryGetFolderFromPathAsync(store.ArchiveFolder);
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = LocalArchiveStrings.Get(multiple ? "PickParts" : "PickInstaller"),
                AllowMultiple = multiple,
                SuggestedStartLocation = suggested
            });
            return files.Select(item => item.TryGetLocalPath() ?? string.Empty).ToArray();
        }
    }

    private void CloseDialog(object? sender, RoutedEventArgs args) => Close();
}
