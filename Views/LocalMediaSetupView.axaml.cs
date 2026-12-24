using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.ViewModels;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.Views;

public partial class LocalMediaSetupView : Window
{
    private IStorageProvider? _pickerOverride;
    private LocalMediaSetupViewModel Model => (LocalMediaSetupViewModel)DataContext!;
    private IStorageProvider Picker => _pickerOverride ?? StorageProvider;

    public LocalMediaSetupView()
    {
        AvaloniaXamlLoader.Load(this);
        Opened += (_, _) =>
        {
            if (DataContext is not LocalMediaSetupViewModel { LocalFamily: not null }) return;
            var screen = Screens.ScreenFromWindow(this);
            Height = Math.Min(760, screen == null ? 760 : screen.WorkingArea.Height / screen.Scaling - 48);
        };
    }

    internal Task<bool> OpenAsync(Window owner, IStorageProvider? storage, bool selectFileImmediately = true)
    {
        _pickerOverride = storage;
        if (selectFileImmediately)
        {
            Opened += SelectInitialFile;
            async void SelectInitialFile(object? sender, EventArgs e)
            {
                Opened -= SelectInitialFile;
                await ChooseFilesAsync();
            }
        }
        return ShowDialog<bool>(owner);
    }

    private async void ChooseFiles(object? sender, RoutedEventArgs e) => await ChooseFilesAsync();
    private async Task ChooseFilesAsync() => await BrowseAsync(async () =>
    {
        var files = await Picker.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Model.FileLabel, AllowMultiple = !Model.IsAdditional
        });
        if (files.Count == 0)
            return;
        // An explicitly selected multipart installer stays in its original folder.
        // Other multiple selections use the existing combine/separate-media commands.
        if (files.Count > 1)
        {
            var executable = await Task.Run(() => MultipartEntry(files.Select(file => file.TryGetLocalPath()).ToArray()));
            if (executable != null)
            {
                Model.SetSource(executable.Path, executable);
                Model.MultipartDirectBatch = new(files);
            }
            else
            {
                Model.Batch = new(files);
                Close(true);
            }
            return;
        }
        await UseSourceAsync(files[0], null);
    });

    internal static LocalInstallerSource? MultipartEntry(string?[] selected)
    {
        var executables = selected.Where(path => path?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true).Take(2).ToArray();
        if (executables is not [string executable] || selected.All(path => path == executable))
            return null;
        var prefix = Path.GetFileNameWithoutExtension(executable) + "-";
        var parent = Path.GetDirectoryName(executable);
        return selected.Where(path => path != executable).All(path => path != null &&
            Path.GetDirectoryName(path) == parent && IsPart(Path.GetFileName(path), prefix))
            ? LocalInstallerSource.Inspect(executable) : null;

        static bool IsPart(string name, string prefix) => name.Length > prefix.Length + 4 &&
            name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - 4), out var part) && part > 0;
    }

    private async void ChooseFolder(object? sender, RoutedEventArgs e) => await BrowseAsync(async () =>
    {
        var folders = await Picker.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Model.SelectFolderLabel });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } folder)
            return;
        var files = await Picker.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Get("ChooseFromFolder", "Choose the start file or installer in the selected folder"),
            SuggestedStartLocation = folders[0]
        });
        if (files.Count > 0)
            await UseSourceAsync(files[0], folder);
    });

    private async Task UseSourceAsync(IStorageFile file, string? folder)
    {
        if (file.TryGetLocalPath() is not { } path)
            throw new IOException(Get("LocalFileRequired", "Choose a file on a local filesystem."));
        if (folder != null && !StoreMutationSafety.Contains(folder, path))
            throw new IOException(Get("OutsideFolder", "Select files or subfolders inside the source folder."));
        var installer = await Task.Run(() => LocalInstallerSource.Inspect(path));
        Model.SetSource(path, installer, folder);
    }

    private async void ChooseDestination(object? sender, RoutedEventArgs e) =>
        await ChooseDirectoryAsync(Model.DestinationLabel, folder =>
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Model.Destination));
            Model.Destination = Model.ShowsCopyOptions ? Path.Combine(folder, name) : folder;
        });

    private async void ChoosePrefix(object? sender, RoutedEventArgs e) =>
        await ChooseDirectoryAsync(Model.PrefixLabel, folder => Model.Prefix = folder);

    private async void ChooseWorkingDirectory(object? sender, RoutedEventArgs e) =>
        await ChooseDirectoryAsync(Model.WorkingDirectoryLabel, folder => Model.WorkingDirectory = folder);

    private async Task ChooseDirectoryAsync(string title, Action<string> accept) => await BrowseAsync(async () =>
    {
        var folders = await Picker.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
            accept(path);
    });

    private async void ChooseCopyFiles(object? sender, RoutedEventArgs e) => await BrowseAsync(async () =>
    {
        var paths = await Picker.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Model.AddFilesLabel, AllowMultiple = true, SuggestedStartLocation = await CopyStartLocation()
        });
        AddSelection(paths.Select(file => file.TryGetLocalPath()));
    });

    private async void ChooseCopyFolders(object? sender, RoutedEventArgs e) => await BrowseAsync(async () =>
    {
        var paths = await Picker.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Model.AddFoldersLabel, AllowMultiple = true, SuggestedStartLocation = await CopyStartLocation()
        });
        AddSelection(paths.Select(folder => folder.TryGetLocalPath()));
    });

    private Task<IStorageFolder?> CopyStartLocation() => Picker.TryGetFolderFromPathAsync(Model.CopySourceDirectory);

    private void AddSelection(System.Collections.Generic.IEnumerable<string?> paths)
    {
        var selected = paths.OfType<string>().ToArray();
        if (selected.Any(path => path == Model.CopySourceDirectory || !StoreMutationSafety.Contains(Model.CopySourceDirectory, path)))
            throw new IOException(Get("OutsideFolder", "Select files or subfolders inside the source folder."));
        Model.AddCopySelection(selected);
    }

    private async Task BrowseAsync(Func<Task> action)
    {
        if (Model.Busy)
            return;
        Model.Busy = true;
        Model.Error = "";
        try { await action(); }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (IsVisible)
                Model.Error = ex.Message;
        }
        finally { Model.Busy = false; }
    }

    private async void CopyWindowsTarget(object? sender, RoutedEventArgs e)
    {
        if (Clipboard != null && Model.WindowsTarget.Length > 0)
            await Clipboard.SetTextAsync(Model.WindowsTarget);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
    private async void SelectAvailableDlcs(object? sender, RoutedEventArgs e)
    {
        if (Model.Busy || Model.ArchiveDlcs is not { } dlcs)
            return;
        Model.Busy = true;
        try { await dlcs.SelectAvailableAsync(details => ConfirmArchiveCompatibilityAsync(this, details)); }
        finally { Model.Busy = false; }
    }

    internal static Task<bool> ConfirmArchiveCompatibilityAsync(Window owner, string[] details) =>
        DesktopDialogs.ShowConfirmAsync(owner, Get("ArchiveDlcCompatibilityConfirm",
            "Retromind could not verify that these add-ons work with the selected game version. Install these exact variants anyway?"),
            details: details, preferCancel: true, constrainDetailsWidth: true);

    private async void Confirm(object? sender, RoutedEventArgs e)
    {
        if (!Model.Ready)
            return;
        try
        {
            Model.Validate();
            if (Model.ConfirmArchiveInstall is { } confirm)
            {
                Model.Busy = true;
                try
                {
                    if (!await confirm(this))
                        return;
                }
                finally { Model.Busy = false; }
            }
            if (!Model.IsInstalling && !Model.ShowsCopyOptions)
                Model.Batch = Model.MultipartDirectBatch;
            Close(true);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Model.Error = ex.Message;
        }
    }
}
