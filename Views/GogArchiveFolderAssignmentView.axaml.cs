using Avalonia.Controls;
using Avalonia.Interactivity;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class GogArchiveFolderAssignmentView : Window
{
    public GogArchiveFolderAssignmentView() => InitializeComponent();

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GogArchiveInventoryViewModel model || !model.CanWriteAssignments)
            return;

        FolderError.IsVisible = false;
        await model.BrowseAssignmentFolderAsync(async () =>
        {
            var folder = await GogArchiveInventoryView.ChooseFolderAsync(this);
            return IsVisible ? folder : null;
        }, message =>
        {
            FolderError.Text = message;
            FolderError.IsVisible = true;
        });
    }

    private void OnAssign(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GogArchiveInventoryViewModel { CanSubmitFolderAssignment: true })
            Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
