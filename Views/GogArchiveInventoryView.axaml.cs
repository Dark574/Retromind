using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class GogArchiveInventoryView : Window
{
    private GogArchiveInventoryViewModel? _model;
    private GogArchiveImportProductView? _importPicker;
    private GogArchiveImportResultsView? _importResults;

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
        _importResults?.Close();
        _model = model;
        if (_model != null)
            _model.PropertyChanged += OnArchiveModelChanged;
    }

    private async void OnArchiveModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not GogArchiveInventoryViewModel model)
            return;
        if (e.PropertyName == nameof(GogArchiveInventoryViewModel.LastImportVerification) && model.LastImportVerification == null)
        {
            _importResults?.Close();
            return;
        }
        if (e.PropertyName != nameof(GogArchiveInventoryViewModel.IsImportPickerOpen))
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

    private void OnShowImportVerificationResults(object? sender, RoutedEventArgs e)
    {
        if (!IsVisible || _model is not { IsTargetLocked: false, LastImportVerification: { } report })
            return;

        ImportResultsOpenError.IsVisible = false;
        var dialog = _importResults;
        try
        {
            if (dialog != null)
            {
                dialog.DataContext = report;
                dialog.Activate();
                return;
            }

            dialog = new GogArchiveImportResultsView();
            _importResults = dialog;
            dialog.Closed += (_, _) => _importResults = null;
            dialog.DataContext = report;
            // This read-only report can stay open without taking away input from the archive.
            dialog.Show(this);
        }
        catch (Exception ex)
        {
            _importResults = null;
            if (dialog?.PlatformImpl != null)
                dialog.Close();
            ImportResultsOpenError.IsVisible = true;
            App.Current?.Services?.GetService<IErrorService>()?.Report(new ErrorReport(
                "GogArchive.ImportResultsOpenFailed", ErrorSeverity.Warning, nameof(GogArchiveInventoryView),
                GogArchiveStrings.ImportResultsOpenFailed, Context: new Dictionary<string, string> { ["ExceptionType"] = ex.GetType().Name }));
        }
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
