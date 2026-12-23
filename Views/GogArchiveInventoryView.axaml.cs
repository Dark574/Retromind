using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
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
    private GameArchiveProductKey? _detailsProduct;
    private long _archiveScrollVersion;
    private ContextMenu? _archiveContextMenu;
    private Avalonia.Vector? _ignoredReturnOffset, _ignoredReturnDetails;
    private (string Search, string? Source, string? Offer, string? Local, string? Platform, string? Language, string? Cleanup)? _tableFilter;

    public GogArchiveInventoryView()
    {
        InitializeComponent();
        ArchiveProductList.AddHandler(KeyDownEvent, OnArchiveProductKeyDown, RoutingStrategies.Tunnel);
        ArchiveProductList.AddHandler(PointerWheelChangedEvent, (_, _) => _archiveScrollVersion++, RoutingStrategies.Tunnel, handledEventsToo: true);
        ArchiveProductList.AddHandler(PointerPressedEvent, (_, _) => _archiveScrollVersion++, RoutingStrategies.Tunnel, handledEventsToo: true);
        ArchiveProductList.AddHandler(PointerMovedEvent, (_, args) =>
        {
            if (args.GetCurrentPoint(ArchiveProductList).Properties.IsLeftButtonPressed) _archiveScrollVersion++;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        IgnoredTableScroll.SizeChanged += (_, args) => IgnoredTable.Width = Math.Max(1040, args.NewSize.Width);
        foreach (var splitter in ArchiveColumnHeader.Children.Concat(ImportColumnHeader.Children).Concat(IgnoredColumnHeader.Children).OfType<GridSplitter>())
        {
            splitter.DragCompleted += (sender, _) => SaveColumnWidths(sender);
            splitter.KeyUp += (sender, args) =>
            {
                if (args.Key is Key.Left or Key.Right)
                    SaveColumnWidths(sender);
            };
        }
        IgnoredFileList.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (_model is { } model && args.Key == Key.A && args.KeyModifiers.HasFlag(KeyModifiers.Control) &&
                model.SelectAllIgnored.CanExecute(null))
            {
                model.SelectAllIgnored.Execute(null);
                args.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        IgnoredFileList.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (args.GetCurrentPoint(IgnoredFileList).Properties.IsRightButtonPressed &&
                args.Source is Avalonia.Visual visual &&
                (visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>())?.DataContext is GogArchiveInventoryViewModel.IgnoredRow row &&
                !row.Marked)
                _model?.SetIgnoredSelection([row]);
        }, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => ObserveModel(DataContext as GogArchiveInventoryViewModel);
        Activated += (_, _) => _model?.RefreshArchiveCleanupPolicy();
        Closed += (_, _) => ObserveModel(null);
    }

    private void SaveColumnWidths(object? source)
    {
        if (_model is not { } model || source is not GridSplitter { Parent: Grid header }) return;
        if (header == IgnoredColumnHeader)
        {
            var definitions = header.ColumnDefinitions;
            model.IgnoredColumns.Installer = definitions[1].Width;
            model.IgnoredColumns.Folder = definitions[3].Width;
            model.IgnoredColumns.Kind = definitions[5].Width;
            model.IgnoredColumns.Status = definitions[7].Width;
            return;
        }
        var isImport = header == ImportColumnHeader;
        if (!isImport && header != ArchiveColumnHeader) return;

        // GridSplitter writes local column widths. Share them with the rows after the resize.
        var columns = isImport ? model.ImportColumns : model.GameArchiveColumns;
        var widths = header.ColumnDefinitions.Where((_, index) => index % 2 == 1).Select(column => column.Width).ToArray();
        columns.SetWidths(widths, includeFolder: isImport, gameArchive: !isImport);
        if (isImport) model.CompleteColumnResize(isImport: true);
        else model.CompleteGameArchiveColumnResize();
    }

    private static void SetHeaderWidths(Grid header, IReadOnlyList<GridLength> widths)
    {
        for (var index = 0; index < widths.Count; index++)
            header.ColumnDefinitions[2 * index + 1].Width = widths[index];
    }

    private void ObserveModel(GogArchiveInventoryViewModel? model)
    {
        if (ReferenceEquals(_model, model))
            return;
        if (_model != null)
            _model.PropertyChanged -= OnArchiveModelChanged;
        _importPicker?.Close();
        _importResults?.Close();
        _archiveContextMenu?.Close();
        _archiveScrollVersion++;
        _detailsProduct = null;
        _tableFilter = null;
        _model = model;
        if (_model != null)
        {
            SetHeaderWidths(ArchiveColumnHeader, _model.GameArchiveColumns.GetWidths(includeFolder: false, gameArchive: true));
            SetHeaderWidths(ImportColumnHeader, _model.ImportColumns.GetWidths(includeFolder: true));
            _model.PropertyChanged += OnArchiveModelChanged;
        }
    }

    private async void OnArchiveModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not GogArchiveInventoryViewModel model)
            return;
        if (e.PropertyName == nameof(GogArchiveInventoryViewModel.SelectedArchiveTab))
        {
            if (model.IsIgnoredPage)
            {
                _ignoredReturnOffset = (ArchiveProductList.Scroll as ScrollViewer)?.Offset;
                _ignoredReturnDetails = ArchiveDetailsScroll.Offset;
            }
            else if (model.IsArchiveHome && _ignoredReturnOffset is { } offset)
            {
                var details = _ignoredReturnDetails;
                _ignoredReturnOffset = null;
                _ignoredReturnDetails = null;
                var version = ++_archiveScrollVersion;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(model, _model) || !model.IsArchiveHome || version != _archiveScrollVersion) return;
                    if (ArchiveProductList.Scroll is ScrollViewer scroll) scroll.Offset = offset;
                    if (details is { } detailOffset) ArchiveDetailsScroll.Offset = detailOffset;
                }, DispatcherPriority.Loaded);
            }
        }
        if (e.PropertyName == nameof(GogArchiveInventoryViewModel.SelectedGameArchiveRow))
        {
            _archiveContextMenu?.Close();
            var product = model.SelectedGameArchiveRow?.Key;
            if (product != _detailsProduct)
            {
                _detailsProduct = product;
                ArchiveDetailsScroll.ScrollToHome();
                ArchiveTechnicalDetails.IsExpanded = false;
                ItchDetailsScroll.ScrollToHome();
                ItchTechnicalDetails.IsExpanded = false;
            }
        }
        if (e.PropertyName == nameof(GogArchiveInventoryViewModel.GameArchiveRows))
        {
            _archiveContextMenu?.Close();
            PreserveArchiveScroll(model);
        }
        if (e.PropertyName is nameof(GogArchiveInventoryViewModel.SelectedOverviewGeneration) or
            nameof(GogArchiveInventoryViewModel.SelectedItchPackage) or nameof(GogArchiveInventoryViewModel.SelectedLocalPackage))
            _archiveContextMenu?.Close();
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

    private void PreserveArchiveScroll(GogArchiveInventoryViewModel model)
    {
        var version = ++_archiveScrollVersion;
        var filter = (model.TitleSearch, model.ArchiveSourceFilter?.Key, model.StatusFilter?.Key, model.LocalStatusFilter?.Key,
            model.PlatformFilter?.Key, model.LanguageFilter?.Key, model.CleanupFilter?.Key);
        var unchanged = _tableFilter == filter;
        _tableFilter = filter;
        if (!unchanged || _detailsProduct == null ||
            ArchiveProductList.Scroll is not ScrollViewer scroll || scroll.Offset.Y <= 0)
            return;

        var offset = scroll.Offset;
        var selected = _detailsProduct;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(model, _model) && version == _archiveScrollVersion && _tableFilter == filter &&
                (_detailsProduct == selected || model.GameArchiveRows.All(row => row.Key != selected)))
                scroll.Offset = offset;
        }, DispatcherPriority.Loaded);
    }

    private void OnArchiveProductKeyDown(object? sender, KeyEventArgs e)
    {
        _archiveScrollVersion++;
        if (_model is not { SelectedGameArchiveRow.GogGroup: { } row } model || e.KeyModifiers != KeyModifiers.None)
            return;
        if (row.HasChildren && (e.Key == Key.Right && row.Indicator == "▸" || e.Key == Key.Left && row.Indicator == "▾"))
        {
            model.ToggleDlcGroup.Execute(row);
        }
        else if (e.Key == Key.Left && row.Product.FamilyId != row.Product.Id &&
            model.GameArchiveRows.FirstOrDefault(item => item.GogGroup?.Product.Id == row.Product.FamilyId) is { } parent)
        {
            model.SelectedGameArchiveRow = parent;
        }
        else return;

        e.Handled = true;
        var target = model.SelectedGameArchiveRow;
        ArchiveProductList.ScrollIntoView(target);
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(model, _model) && model.SelectedGameArchiveRow == target &&
                ArchiveProductList.ContainerFromIndex(ArchiveProductList.SelectedIndex) is ListBoxItem item)
                item.Focus(NavigationMethod.Directional);
        }, DispatcherPriority.Loaded);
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

    private void OnArchiveProductContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_model is not { IsArchiveHome: true } model || sender is not ListBox list)
            return;

        var item = (e.Source as Control)?.GetSelfAndVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        var pointer = e.TryGetPosition(list, out _);
        var product = item?.DataContext as GameArchiveRow ?? (pointer ? null : model.SelectedGameArchiveRow);
        if (product == null || product.Historical || product.GogGroup?.Product.Registered == false || !model.GameArchiveRows.Contains(product))
            return;

        model.SelectedGameArchiveRow = product;
        var menu = CreateProductContextMenu(model, product, pointer);
        _archiveContextMenu?.Close();
        _archiveContextMenu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(_archiveContextMenu, menu)) _archiveContextMenu = null; };
        menu.Open(item ?? (Control)list);
        e.Handled = true;
    }

    internal static ContextMenu CreateProductContextMenu(GogArchiveInventoryViewModel model, GameArchiveRow product, bool pointer) =>
        new ContextMenu
        {
            Placement = pointer ? PlacementMode.Pointer : PlacementMode.Bottom,
            ItemsSource = product.Gog is { } row ? new[]
            {
                new MenuItem { Header = GogArchiveStrings.DownloadInstaller, Command = model.DownloadProductInstaller, CommandParameter = row },
                new MenuItem { Header = GogArchiveStrings.OpenArchiveFolder, Command = model.OpenProductFolder, CommandParameter = row },
                new MenuItem { Header = GogArchiveStrings.SearchProductUpdates, Command = model.CheckGogProductUpdates, CommandParameter = row },
                new MenuItem { Header = GogArchiveStrings.ProviderVerification, Command = model.CompareProductInstallers, CommandParameter = row },
                new MenuItem { Header = GogArchiveStrings.ChangeArchiveFolder, Command = model.ChangeProductFolder, CommandParameter = row },
                new MenuItem { Header = GogArchiveStrings.RemoveArchiveAssignment, Command = model.RemoveProductAssignment, CommandParameter = row }
            } : new[]
            {
                new MenuItem { Header = GameArchiveStrings.InstallItch, Command = model.InstallItchArchive },
                new MenuItem { Header = GameArchiveStrings.SearchItchProductUpdates, Command = model.CheckItchProductUpdates, CommandParameter = product,
                    IsVisible = product.Key.Source == GameArchiveSource.Itch },
                new MenuItem { Header = GameArchiveStrings.DownloadItchProductUpdates, Command = model.DownloadItchProductUpdates, CommandParameter = product,
                    IsVisible = product.Key.Source == GameArchiveSource.Itch },
                new MenuItem { Header = GameArchiveStrings.DownloadDetectedItchUpdate, Command = model.DownloadDetectedItchUpdate, CommandParameter = product,
                    IsVisible = product.Key.Source == GameArchiveSource.Itch },
                new MenuItem { Header = GogArchiveStrings.OpenArchiveFolder, Command = model.OpenItchArchiveFolder }
            }
        };

    internal Task<bool> LaunchArchiveFolderAsync(string path, CancellationToken ct) =>
        OperatingSystem.IsLinux() ? SystemFileManagerLauncher.OpenLinuxDirectoryAsync(path, ct) :
            Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));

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

    internal Task<string?> ChooseFolderAsync() => ChooseFolderAsync(this);
    internal Task<string?> ChooseFolderAsync(string initial) => ChooseFolderAsync(this, initial);

    internal static async Task<string?> ChooseFolderAsync(TopLevel owner, string? initial = null)
    {
        if (!owner.StorageProvider.CanPickFolder)
            return null;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            SuggestedStartLocation = initial == null ? null : await owner.StorageProvider.TryGetFolderFromPathAsync(initial),
            Title = DownloadStrings.Archive,
            AllowMultiple = false
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }
}
