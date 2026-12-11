using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Retromind.Resources;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class GogArchiveInventoryView : Window
{
    private GogArchiveInventoryViewModel? _model;
    private GogArchiveImportProductView? _importPicker;

    public GogArchiveInventoryView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => ObserveModel(DataContext as GogArchiveInventoryViewModel);
        Closed += (_, _) => ObserveModel(null);
    }

    private void ObserveModel(GogArchiveInventoryViewModel? model)
    {
        if (ReferenceEquals(_model, model))
            return;
        if (_model != null)
            _model.PropertyChanged -= OnArchiveModelChanged;
        _importPicker?.Close();
        _model = model;
        if (_model != null)
            _model.PropertyChanged += OnArchiveModelChanged;
    }

    private async void OnArchiveModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GogArchiveInventoryViewModel.IsImportPickerOpen) ||
            sender is not GogArchiveInventoryViewModel model)
            return;
        if (!model.IsImportPickerOpen)
        {
            _importPicker?.Close();
            return;
        }
        if (!IsVisible || _importPicker != null)
            return;

        var picker = new GogArchiveImportProductView { DataContext = model };
        _importPicker = picker;
        try { await picker.ShowDialog(this); }
        finally
        {
            _importPicker = null;
            model.CloseImportPicker();
        }
    }

    private void OnImportRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_model is not { } model || sender is not Control { DataContext: GogArchiveInventoryViewModel.ImportRow row } ||
            e.Source is Control source && source.GetSelfAndVisualAncestors().Any(visual => visual is CheckBox))
            return;

        model.SelectedImportRow = row;
        if (!model.OpenImportPicker.CanExecute(null))
            return;
        e.Handled = true;
        model.OpenImportPicker.Execute(null);
    }

    private async void OnShowImportVerificationResults(object? sender, RoutedEventArgs e)
    {
        if (_model is { IsTargetLocked: false, LastImportVerification: { } report })
            await new GogArchiveImportResultsView { DataContext = report }.ShowDialog(this);
    }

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
