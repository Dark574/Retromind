using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Retromind.ViewModels;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.Views;

public partial class LocalInstallFinishView : Window
{
    private LocalInstallFinishViewModel Model => (LocalInstallFinishViewModel)DataContext!;
    public LocalInstallFinishView()
    {
        AvaloniaXamlLoader.Load(this);
        Closing += (_, args) => args.Cancel = Model.Busy;
    }

    private async void Browse(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Model.Browse,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(Model.Destination)
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } file)
            Model.SelectManual(file);
    }

    private async void Test(object? sender, RoutedEventArgs e)
    {
        if (!Model.CanUse || Model.Selected is not { } selected)
            return;
        Model.Busy = true;
        try { Model.Error = await Model.TestLaunch(selected) ?? ""; }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            Model.Error = ex.Message;
        }
        finally { Model.Busy = false; }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
    private void Finish(object? sender, RoutedEventArgs e)
    {
        if (!File.Exists(Model.StartFile))
        {
            Model.Error = Get("MissingStartFile", "The selected start file is unavailable.");
            return;
        }
        Close(true);
    }
}
