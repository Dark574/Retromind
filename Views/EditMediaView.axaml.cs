using Avalonia.Controls;
using Avalonia.Data.Converters;
using Retromind.Models;
using Retromind.Resources;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class EditMediaView : Window
{
    public static IValueConverter MediaFileTypeLabel { get; } = new FuncValueConverter<AssetType, string>(ShelfStrings.ArtworkName);
    public EditMediaView()
    {
        InitializeComponent();
        Closed += OnWindowClosed;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is EditMediaViewModel { IsEditorBusy: true })
            e.Cancel = true;

        base.OnClosing(e);
    }

    private void OnWindowClosed(object? sender, System.EventArgs e)
    {
        if (DataContext is System.IDisposable disposable)
            disposable.Dispose();
    }
}
