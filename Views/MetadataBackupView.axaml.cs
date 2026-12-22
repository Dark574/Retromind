using System;
using System.Threading.Tasks;
using System.ComponentModel;
using Avalonia.Threading;
using Avalonia.Controls;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class MetadataBackupView : Window
{
    private MetadataBackupViewModel? _viewModel;
    private bool _allowClose;

    public MetadataBackupView()
    {
        InitializeComponent();
        BackupList.SizeChanged += (_, _) => ScrollSelectedBackupIntoView();
        DataContextChanged += OnDataContextChanged;
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachViewModel();
        _viewModel = DataContext as MetadataBackupViewModel;
        if (_viewModel == null)
            return;

        _viewModel.PropertyChanged += KeepSelectionVisible;
        _viewModel.RequestConfirmation += ShowConfirmationAsync;
        _viewModel.RequestClose += CloseFromViewModel;
    }

    private void KeepSelectionVisible(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MetadataBackupViewModel.HasCombinedPreview) or nameof(MetadataBackupViewModel.Areas))
            ScrollSelectedBackupIntoView();
    }

    private void ScrollSelectedBackupIntoView() => Dispatcher.UIThread.Post(() =>
    {
        if (_viewModel?.SelectedBackup is { } selected && IsVisible) BackupList.ScrollIntoView(selected);
    }, DispatcherPriority.Background);

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (_viewModel != null)
            await _viewModel.LoadAsync();
    }

    private async Task<bool> ShowConfirmationAsync(string message)
    {
        var confirm = new ConfirmView { DataContext = message };
        return await confirm.ShowDialog<bool>(this);
    }

    private void CloseFromViewModel(bool restoreCompleted)
    {
        _allowClose = true;
        Close(restoreCompleted);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowClose && _viewModel?.IsBusy == true)
        {
            e.Cancel = true;
            return;
        }

        base.OnClosing(e);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        DetachViewModel();
    }

    private void DetachViewModel()
    {
        if (_viewModel == null)
            return;

        _viewModel.PropertyChanged -= KeepSelectionVisible;
        _viewModel.RequestConfirmation -= ShowConfirmationAsync;
        _viewModel.RequestClose -= CloseFromViewModel;
        _viewModel = null;
    }
}
