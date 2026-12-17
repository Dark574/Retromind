using System;
using System.Linq;
using Avalonia.Controls;
using Retromind.Models;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private readonly AppSettings? _profileSettings;
    private readonly Action? _saveProfileSettings;

    internal void CompleteColumnResize(bool isImport)
    {
        if (_disposed || _profileSettings == null) return;
        var columns = isImport ? ImportColumns : ArchiveColumns;
        if (columns.Commit(includeFolder: isImport) is not { } widths) return;

        if (isImport)
            _profileSettings.GogArchiveImportColumnWidths = widths;
        else
            _profileSettings.GogArchiveOverviewColumnWidths = widths;
        _saveProfileSettings?.Invoke();
    }

    internal void CompleteGameArchiveColumnResize()
    {
        if (!_disposed && _profileSettings != null && GameArchiveColumns.Commit(includeFolder: false, gameArchive: true) is { } widths)
        {
            _profileSettings.GogArchiveOverviewColumnWidths = widths;
            _saveProfileSettings?.Invoke();
        }
    }

    public sealed class ImportColumnLayout : ViewModelBase
    {
        private const double WeightTolerance = 0.000001;
        private GridLength _folder = Star(1);
        private GridLength _installer = Star(2);
        private GridLength _product = Star(1);
        private GridLength _kind = Star(0.75);
        private GridLength _status = Star(0.9);
        private GridLength _updates = Star(1);
        private double[] _committedWidths = [];

        public GridLength Folder { get => _folder; set => SetProperty(ref _folder, value); }
        public GridLength Installer { get => _installer; set => SetProperty(ref _installer, value); }
        public GridLength Product { get => _product; set => SetProperty(ref _product, value); }
        public GridLength Kind { get => _kind; set => SetProperty(ref _kind, value); }
        public GridLength Status { get => _status; set => SetProperty(ref _status, value); }
        public GridLength Updates { get => _updates; set => SetProperty(ref _updates, value); }

        // The stored weights follow visual column order. A unit total keeps them independent of window size.
        internal void Restore(double[]? widths, bool includeFolder, bool gameArchive = false)
        {
            if (widths?.Length == (gameArchive ? 6 : includeFolder ? 5 : 4) &&
                widths.All(width => width is > 0 and <= 1) && Math.Abs(widths.Sum() - 1) < WeightTolerance)
                SetWidths(widths.Select(Star).ToArray(), includeFolder, gameArchive);
            _committedWidths = ReadWeights(includeFolder, gameArchive) ?? [];
        }

        internal GridLength[] GetWidths(bool includeFolder, bool gameArchive = false) =>
            gameArchive ? [Installer, Folder, Kind, Product, Updates, Status] :
                includeFolder ? [Folder, Installer, Product, Kind, Status] : [Installer, Kind, Product, Status];

        internal void SetWidths(GridLength[] widths, bool includeFolder, bool gameArchive = false)
        {
            if (gameArchive)
                (Installer, Folder, Kind, Product, Updates, Status) = (widths[0], widths[1], widths[2], widths[3], widths[4], widths[5]);
            else if (includeFolder)
                (Folder, Installer, Product, Kind, Status) = (widths[0], widths[1], widths[2], widths[3], widths[4]);
            else
                (Installer, Kind, Product, Status) = (widths[0], widths[1], widths[2], widths[3]);
        }

        internal double[]? Commit(bool includeFolder, bool gameArchive = false)
        {
            var weights = ReadWeights(includeFolder, gameArchive);
            if (weights == null || weights.Length == _committedWidths.Length &&
                weights.Zip(_committedWidths).All(pair => Math.Abs(pair.First - pair.Second) < WeightTolerance))
                return null;

            _committedWidths = weights;
            return weights;
        }

        private double[]? ReadWeights(bool includeFolder, bool gameArchive)
        {
            var columns = GetWidths(includeFolder, gameArchive);
            var total = columns.Sum(column => column.Value);
            return double.IsFinite(total) && columns.All(column => column.IsStar && column.Value > 0)
                ? columns.Select(column => column.Value / total).ToArray() : null;
        }

        private static GridLength Star(double width) => new(width, GridUnitType.Star);
    }
}
