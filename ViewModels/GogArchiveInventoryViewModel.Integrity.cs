using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private IReadOnlyList<IntegrityProduct> _integrityProducts = [];
    private IReadOnlyList<IntegrityRow> _integrityRows = [];
    private string _integrityProgress = string.Empty, _integrityResult = string.Empty;
    private double _integrityPercent;
    private bool _isIntegrityRunning;

    public IRelayCommand OpenProviderVerification { get; private set; } = null!;
    public IAsyncRelayCommand CheckIntegrity { get; private set; } = null!;
    public IAsyncRelayCommand CheckSelectedIntegrity { get; private set; } = null!;
    public IReadOnlyList<IntegrityProduct> IntegrityProducts { get => _integrityProducts; private set => SetProperty(ref _integrityProducts, value); }
    public IReadOnlyList<IntegrityRow> IntegrityRows { get => _integrityRows; private set => SetProperty(ref _integrityRows, value); }
    public string IntegrityProgress { get => _integrityProgress; private set => SetProperty(ref _integrityProgress, value); }
    public string IntegrityResult { get => _integrityResult; private set => SetProperty(ref _integrityResult, value); }
    public double IntegrityPercent { get => _integrityPercent; private set => SetProperty(ref _integrityPercent, value); }
    public bool IsIntegrityRunning { get => _isIntegrityRunning; private set => SetProperty(ref _isIntegrityRunning, value); }

    private void ConfigureIntegrity()
    {
        CheckIntegrity = new AsyncRelayCommand(ct => RunIntegrityAsync([], ct), CanCheckIntegrity);
        CheckSelectedIntegrity = new AsyncRelayCommand(ct => RunIntegrityAsync(
            IntegrityProducts.Where(product => product.Marked).Select(product => product.Id), ct),
            () => CanCheckIntegrity() && IntegrityProducts.Any(product => product.Marked));
        OpenProviderVerification = new RelayCommand(() => SelectedArchiveTab = 6);
    }

    private void OpenIntegrityPage()
    {
        var checkedProducts = IntegrityProducts.Where(row => row.Marked).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        IntegrityProducts = _overviewProducts.Where(row => row.Registered)
            .Select(row => new IntegrityProduct(row.Id, row.Id == row.FamilyId ? row.Title : $"    {row.Title} · {GogArchiveStrings.Get("Integrity.Dlc", "DLC")}",
                checkedProducts.Contains(row.Id) || checkedProducts.Count == 0 && SelectedOverviewProduct?.Id == row.Id,
                () => CheckSelectedIntegrity.NotifyCanExecuteChanged())).ToArray();
        SelectedArchiveTab = 3;
        CheckSelectedIntegrity.NotifyCanExecuteChanged();
    }

    private bool CanCheckIntegrity() => !IsTargetLocked && RegisteredArchiveProducts > 0 && ConfirmedSelectionFor(Root) != null;

    private async Task RunIntegrityAsync(IEnumerable<string> productIds, CancellationToken ct)
    {
        if (!CanCheckIntegrity() || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        var ids = productIds.ToHashSet(StringComparer.Ordinal);
        IsPackageBusy = true;
        IsIntegrityRunning = true;
        IntegrityRows = [];
        IntegrityResult = string.Empty;
        UpdateIntegrityProgress(new(0, 0, 0));
        try
        {
            var progress = new Progress<GogArchiveIntegrityProgress>(value =>
            {
                if (!_disposed && IsIntegrityRunning)
                    UpdateIntegrityProgress(value);
            });
            var result = await _manifestStore.CheckIntegrityAsync(settings, ids, progress, ct);
            if (_disposed)
                return;
            UpdateIntegrityProgress(result.Progress);
            var outcome = Equals(settings, ConfirmedSelectionFor(Root)) ? result.Status : GogArchiveIntegrityStatus.Changed;
            IntegrityResult = GogArchiveStrings.Get("Integrity.Status." + outcome, outcome.ToString());
            IntegrityRows = result.Files.OrderBy(file => file.Finding == GogArchiveIntegrityFinding.Match)
                .Select(file => new IntegrityRow(file)).ToArray();
        }
        finally
        {
            IsIntegrityRunning = false;
            IsPackageBusy = false;
        }
    }

    private void UpdateIntegrityProgress(GogArchiveIntegrityProgress value)
    {
        IntegrityPercent = value.TotalFiles == 0 ? 0 : 100d * value.CheckedFiles / value.TotalFiles;
        IntegrityProgress = Format("Integrity.Progress", "{0} of {1} file paths checked · {2} read",
            value.CheckedFiles, value.TotalFiles, GogInstallSpaceService.FormatByteSize(value.BytesRead));
    }

    public sealed class IntegrityProduct : ViewModelBase
    {
        private readonly Action _changed;
        private bool _marked;

        internal IntegrityProduct(string id, string title, bool marked, Action changed)
        {
            Id = id;
            Title = title;
            _marked = marked;
            _changed = changed;
        }

        public string Id { get; }
        public string Title { get; }
        public bool Marked { get => _marked; set { if (SetProperty(ref _marked, value)) _changed(); } }
    }

    public sealed class IntegrityRow
    {
        private readonly GogArchiveIntegrityFile _file;
        internal IntegrityRow(GogArchiveIntegrityFile file) => _file = file;
        public string Product => _file.Product;
        public string Path => _file.RelativePath;
        public string FileName => System.IO.Path.GetFileName(Path);
        public string Version => _file.Version ?? string.Empty;
        public string Status => GogArchiveStrings.Get("Integrity.File." + _file.Finding, _file.Finding.ToString()) +
            (_file.ReceiptProblem is { } problem ? " · " + GogArchiveStrings.Get("ReceiptProblem." + problem, problem.ToString()) : string.Empty);
        public string Details => string.Join(Environment.NewLine, new[] { Path, Status, _file.Generation }.OfType<string>());
    }
}
