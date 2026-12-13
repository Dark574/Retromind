using System;
using System.ComponentModel;
using Avalonia.Controls;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class EmulatorSettingsView : UserControl
{
    private SettingsViewModel? _viewModel;

    public EmulatorSettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as SettingsViewModel;
        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        UpdateRunnerSelection();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedEmulatorRunnerVersionOptions))
            UpdateRunnerSelection();
    }

    private void UpdateRunnerSelection()
    {
        // Replacing the list clears Avalonia's selection. Apply the saved choice after the list.
        EmulatorRunnerVersion.SelectionChanged -= OnRunnerSelected;
        EmulatorRunnerVersion.ItemsSource = _viewModel?.SelectedEmulatorRunnerVersionOptions;
        EmulatorRunnerVersion.SelectedItem = _viewModel?.SelectedEmulatorRunnerVersion;
        EmulatorRunnerVersion.SelectionChanged += OnRunnerSelected;
    }

    private void OnRunnerSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_viewModel != null && EmulatorRunnerVersion.SelectedItem is SettingsViewModel.RunnerVersionSelectionOption option)
            _viewModel.SelectedEmulatorRunnerVersion = option;
    }
}
