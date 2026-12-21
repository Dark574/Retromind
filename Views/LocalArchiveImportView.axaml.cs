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

    internal async Task<LocalArchiveImportViewModel> OpenAsync(Window owner, LocalArchiveStore store,
        Func<string, CancellationToken, Task<bool>> openFolder, LocalArchivePackageEdit? edit = null,
        LocalArchiveCatalog? catalog = null, Func<LocalArchivePackageKey, bool>? packageInUse = null,
        Func<LocalArchiveManifest?, System.Collections.Generic.IReadOnlyList<LocalArchiveGameChoice>>? gameChoices = null, string[]? prefill = null,
        Func<LocalArchiveSelection, LocalArchiveGameLink?>? suggestGame = null)
    {
        var model = new LocalArchiveImportViewModel(store, PickAsync, openFolder, edit, catalog, packageInUse, gameChoices,
            gameChoices == null ? null : (choices, current) =>
                new LocalArchiveGamePickerView { DataContext = new LocalArchiveGamePickerViewModel(choices, current) }
                    .ShowDialog<LocalArchiveGameChoice?>(this), PickTargetAsync, suggestGame);
        void CloseAfterEdit() => Avalonia.Threading.Dispatcher.UIThread.Post(Close);
        model.EditSaved += CloseAfterEdit;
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
            model.EditSaved -= CloseAfterEdit;
        }
        return model;

        async void OnOpened(object? sender, EventArgs args)
        {
            if (!model.IsEdit)
            {
                await model.Refresh.ExecuteAsync(null);
                if (prefill != null) await model.PrefillAsync(prefill);
            }
        }
        void OnClosing(object? sender, WindowClosingEventArgs args)
        {
            if (!model.Import.IsRunning && !model.ReturnTransfer.IsRunning)
                return;
            args.Cancel = true;
            model.Import.Cancel();
            model.ReturnTransfer.Cancel();
        }

        async Task<string?> PickTargetAsync()
        {
            var suggested = await StorageProvider.TryGetFolderFromPathAsync(store.ArchiveFolder);
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = LocalArchiveStrings.Get("ChooseTarget"),
                SuggestedStartLocation = suggested, AllowMultiple = false
            });
            return folders.FirstOrDefault()?.TryGetLocalPath();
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
