using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private GogArchiveImportPreview? _importPreview;
    private IReadOnlyList<ImportRow> _allImportRows = [];
    private IReadOnlyList<ImportRow> _importRows = [];
    private IReadOnlyList<ImportResultRow> _importResults = [];
    private IReadOnlyList<string> _importProductOptions = [];
    private ImportRow? _selectedImportRow;
    private OverviewFilter? _importFilter;
    private string _importStatus = string.Empty;
    private string _importProductInput = string.Empty;
    private string _importDirectoryInput = string.Empty;
    private bool _importHistorical;

    public IAsyncRelayCommand FindImportSuggestions { get; private set; } = null!;
    public IAsyncRelayCommand ReviewImportChoice { get; private set; } = null!;
    public IAsyncRelayCommand ReviewOpenImports { get; private set; } = null!;
    public IAsyncRelayCommand ContinueImportReview { get; private set; } = null!;
    public IAsyncRelayCommand LeaveImportOpen { get; private set; } = null!;
    public IRelayCommand DiscardImportReview { get; private set; } = null!;
    public IRelayCommand SelectAllImportSuggestions { get; private set; } = null!;
    public IRelayCommand UseImportChoice { get; private set; } = null!;
    public IAsyncRelayCommand SaveImportAssignments { get; private set; } = null!;
    public IAsyncRelayCommand ResumeImport { get; private set; } = null!;

    public IReadOnlyList<OverviewFilter> ImportFilters { get; } =
        new[] { new OverviewFilter(null, GogArchiveStrings.Get("Import.All", "All suggestions")) }
            .Concat(Enum.GetValues<GogArchiveImportStatus>().Select(status => new OverviewFilter(status.ToString(), ImportLabel(status))))
            .ToArray();

    public OverviewFilter? ImportFilter
    {
        get => _importFilter;
        set
        {
            if (SetProperty(ref _importFilter, value))
                FilterImportRows();
        }
    }

    public IReadOnlyList<ImportRow> ImportRows { get => _importRows; private set => SetProperty(ref _importRows, value); }
    public IReadOnlyList<string> ImportProductOptions { get => _importProductOptions; private set => SetProperty(ref _importProductOptions, value); }
    public IReadOnlyList<ImportResultRow> ImportResults { get => _importResults; private set => SetProperty(ref _importResults, value); }
    public string ImportStatus { get => _importStatus; private set => SetProperty(ref _importStatus, value); }
    public bool ImportHistorical { get => _importHistorical; set => SetProperty(ref _importHistorical, value); }

    public string ImportProductInput
    {
        get => _importProductInput;
        set
        {
            if (SetProperty(ref _importProductInput, value ?? string.Empty))
                UseImportChoice.NotifyCanExecuteChanged();
        }
    }

    public string ImportDirectoryInput { get => _importDirectoryInput; set => SetProperty(ref _importDirectoryInput, value ?? string.Empty); }

    public ImportRow? SelectedImportRow
    {
        get => _selectedImportRow;
        set
        {
            if (!SetProperty(ref _selectedImportRow, value))
                return;
            ImportDirectoryInput = value?.Path ?? string.Empty;
            ImportProductInput = value?.ProductId ?? string.Empty;
            UseImportChoice.NotifyCanExecuteChanged();
            ReviewImportChoice.NotifyCanExecuteChanged();
            LeaveImportOpen.NotifyCanExecuteChanged();
        }
    }

    private void ConfigureImport()
    {
        FindImportSuggestions = new AsyncRelayCommand(ct => RunImportPreviewAsync(new(GogArchiveImportAction.Preview), ct), CanReadImport);
        ReviewImportChoice = new AsyncRelayCommand(ct => RunImportPreviewAsync(new(GogArchiveImportAction.Review, SelectedImportRow?.Path), ct),
            () => CanReviewImport() && SelectedImportRow is { CanReview: true });
        ReviewOpenImports = new AsyncRelayCommand(ct => RunImportPreviewAsync(new(GogArchiveImportAction.Review), ct),
            () => CanReviewImport() && _allImportRows.Any(row => row.CanReview));
        ContinueImportReview = new AsyncRelayCommand(ct => RunImportPreviewAsync(new(GogArchiveImportAction.Continue), ct), CanReadImport);
        LeaveImportOpen = new AsyncRelayCommand(ct => RunImportPreviewAsync(new(GogArchiveImportAction.LeaveOpen, SelectedImportRow?.Path), ct),
            () => CanReviewImport() && SelectedImportRow is { CanReview: true });
        DiscardImportReview = new RelayCommand(DiscardImport, () => CanReadImport() &&
            !(_importPreview?.RetryAt > DateTimeOffset.UtcNow));
        SelectAllImportSuggestions = new RelayCommand(SelectAllSuggested, () => CanSaveImport() &&
            _allImportRows.Any(row => row.Status == GogArchiveImportStatus.Suggested && !row.IsManual));
        UseImportChoice = new RelayCommand(ChooseImportProduct, () => CanSaveImport() &&
            SelectedImportRow is { Status: not GogArchiveImportStatus.Confirmed } && !string.IsNullOrWhiteSpace(ImportProductInput));
        SaveImportAssignments = new AsyncRelayCommand(SaveImportAssignmentsAsync, () => CanSaveImport() &&
            _allImportRows.Any(row => row.Chosen && row.CanChoose));
        ResumeImport = new AsyncRelayCommand(ResumeImportAsync, CanAdopt);
        ImportFilter = ImportFilters[0];
    }

    private bool CanReadImport() => !_disposed && !IsTargetLocked && !string.IsNullOrWhiteSpace(Root);

    private bool CanReviewImport() => CanReadImport() && _importPreview is { ReviewPaused: false };

    private void DiscardImport()
    {
        try
        {
            var root = GogInstallerArchive.GetArchiveRoot(new DownloadSettings { GogArchiveDirectory = Root });
            if (_inventory.DiscardImportCheckpoint(GogArchiveInventory.ImportCheckpointPath, root))
                ResetImportPreview();
            else if (_inventory.ImportRetryAt(GogArchiveInventory.ImportCheckpointPath) is { } retryAt)
                ImportStatus = Format("ComparisonRetryAfter", "Retry after {0:g}", retryAt.ToLocalTime());
            else
                ImportStatus = GogArchiveStrings.Get("Catalog.SignInRequired", "Sign in to GOG.");
        }
        catch (Exception ex) when (ex is System.IO.IOException or ArgumentException or UnauthorizedAccessException)
        {
            ImportStatus = GogArchiveStrings.Get("Read.UnsafeOrUnreadable", "The archive could not be read safely.");
        }
    }

    internal Task[] CancelImportPreviewForClose()
    {
        var commands = new[] { FindImportSuggestions, ReviewImportChoice, ReviewOpenImports, ContinueImportReview, LeaveImportOpen };
        var running = commands.Where(command => command.ExecutionTask is { IsCompleted: false }).ToArray();
        foreach (var command in running)
            command.Cancel();
        return running.Select(command => command.ExecutionTask!).ToArray();
    }

    private bool CanSaveImport() => !_disposed && !IsTargetLocked && _importPreview is { } preview &&
        ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration) &&
        preview.ReadStatus is GogArchiveReadStatus.Available or GogArchiveReadStatus.Partial &&
        preview.Manifest.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing &&
        ConfirmedSelectionFor(Root) != null;

    private void RefreshImportCommands()
    {
        FindImportSuggestions.NotifyCanExecuteChanged();
        ReviewImportChoice.NotifyCanExecuteChanged();
        ReviewOpenImports.NotifyCanExecuteChanged();
        ContinueImportReview.NotifyCanExecuteChanged();
        LeaveImportOpen.NotifyCanExecuteChanged();
        DiscardImportReview.NotifyCanExecuteChanged();
        SelectAllImportSuggestions.NotifyCanExecuteChanged();
        UseImportChoice.NotifyCanExecuteChanged();
        SaveImportAssignments.NotifyCanExecuteChanged();
        ResumeImport.NotifyCanExecuteChanged();
    }

    private void ResetImportPreview()
    {
        _importPreview = null;
        _allImportRows = [];
        ImportRows = [];
        SelectedImportRow = null;
        ImportProductOptions = [];
        ImportResults = [];
        ImportStatus = string.Empty;
        RefreshImportCommands();
    }

    private void InvalidateImportPreview()
    {
        if (_importPreview is not { } preview || ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration))
            return;
        ResetImportPreview();
        ImportStatus = GogArchiveStrings.Get("Import.AccountChanged", "The GOG account changed. Find suggestions again.");
    }

    private async Task RunImportPreviewAsync(GogArchiveImportWork work, CancellationToken ct)
    {
        var root = Root;
        var settings = ConfirmedSelectionFor(root) ?? new DownloadSettings { GogArchiveDirectory = root };
        IsPackageBusy = true;
        ImportStatus = GogArchiveStrings.Get("Import.Starting", "Looking for archive assignments…");
        try
        {
            var progress = new Progress<GogArchiveInventoryProgress>(value =>
            {
                if (!_disposed && root == Root && IsPackageBusy && !ct.IsCancellationRequested)
                    ImportStatus = GogArchiveStrings.Get("Phase." + value.Phase, value.Phase.ToString()) + " · " +
                        Format("Import.PreviewProgress", "{0} folders · {1} entries · {2} GOG requests", value.Directories,
                            value.Files, value.MetadataRequests);
            });
            var preview = await _inventory.PreviewImportAsync(_manifestStore, settings, progress, ct,
                work, GogArchiveInventory.ImportCheckpointPath);
            if (_disposed || root != Root)
                return;
            if (!ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration) ||
                preview.CatalogStatus == GogArchiveCatalogStatus.AccountChanged)
            {
                ImportStatus = GogArchiveStrings.Get("Import.AccountChanged", "The GOG account changed. Find suggestions again.");
                return;
            }
            var previous = _importPreview;
            var priorRows = _allImportRows.ToLookup(row => row.OriginalPath, FileSystemPathIdentity.Comparer);
            _importPreview = preview;
            ImportProductOptions = preview.Products.Select(ProductLabel).ToArray();
            _allImportRows = preview.Rows.Select(row =>
            {
                var result = new ImportRow(row, SaveImportAssignments.NotifyCanExecuteChanged);
                if (previous != null && previous.Manifest.Status == preview.Manifest.Status &&
                    previous.Manifest.Assignments.SequenceEqual(preview.Manifest.Assignments) &&
                    ReferenceEquals(previous.AccountGeneration, preview.AccountGeneration))
                {
                    var old = priorRows[row.Path].FirstOrDefault(candidate => candidate.SameEvidence(row));
                    if (old?.Choice is { } choice && old.IsManual && preview.Directories.TryGetValue(old.Path, out var current) &&
                        previous.Directories.TryGetValue(old.Path, out var original) && current == original)
                        result.SetManual(choice, old.Path);
                    else if (old?.Chosen == true)
                        result.Chosen = true;
                }
                return result;
            }).ToArray();
            FilterImportRows();
            var counts = preview.Rows.ToLookup(row => row.Status);
            ImportStatus = Format("Import.PreviewSummary", "{0} suggested · {1} ambiguous · {2} unknown · {3} conflicts · {4} confirmed · {5} not assessed",
                counts[GogArchiveImportStatus.Suggested].Count(), counts[GogArchiveImportStatus.Ambiguous].Count(),
                counts[GogArchiveImportStatus.Unknown].Count(), counts[GogArchiveImportStatus.Conflict].Count(),
                counts[GogArchiveImportStatus.Confirmed].Count(), counts[GogArchiveImportStatus.NotAssessed].Count());
            ImportStatus += " · " + Format("Import.PreviewCounts",
                "{0} folders read · {1} result folders · {2} product rows · {3} provisional · {4} HTTP requests ({5} responses)",
                preview.Metrics.Directories, preview.Rows.Select(row => row.Path).Distinct(FileSystemPathIdentity.Comparer).Count(),
                preview.Rows.Count(row => row.Products.Count > 0), counts[GogArchiveImportStatus.Provisional].Count(),
                preview.Metrics.MetadataRequests, preview.HttpResponses);
            if (preview.ReadStatus != GogArchiveReadStatus.Available)
                ImportStatus += " · " + GogArchiveStrings.Get("Read." + preview.ReadStatus, preview.ReadStatus.ToString());
            if (preview.HttpRestriction is { } restriction)
            {
                ImportStatus += " · " + Format("Import.Interrupted", "GOG interrupted the metadata check (HTTP {0}). Results gathered so far are shown.",
                    (int)restriction.Status);
                if (restriction.Status == System.Net.HttpStatusCode.Unauthorized)
                    ImportStatus += " · " + GogArchiveStrings.Get("Catalog.SignInRequired", "Sign in to GOG.");
            }
            else if (preview.CatalogStatus != GogArchiveCatalogStatus.Available)
                ImportStatus += " · " + GogArchiveStrings.Get("Catalog." + preview.CatalogStatus, preview.CatalogStatus.ToString());
            if (preview.BlockedProduct != null)
                ImportStatus += " · " + Format("Import.BlockedProduct", "Pending GOG product {0}", preview.BlockedProduct);
            if (preview.RetryAt is { } retryAt && retryAt > DateTimeOffset.UtcNow)
                ImportStatus += " · " + Format("ComparisonRetryAfter", "Retry after {0:g}", retryAt.ToLocalTime());
            if (preview.Cancelled)
                ImportStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.") + " · " + ImportStatus;
            if (ConfirmedSelectionFor(root) == null)
                ImportStatus += " · " + GogArchiveStrings.Get("Import.ReadOnly", "Confirm this archive in Download settings to save assignments.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ImportStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private void FilterImportRows()
    {
        var key = ImportFilter?.Key;
        ImportRows = key == null ? _allImportRows : _allImportRows.Where(row => row.Status.ToString() == key).ToArray();
        if (SelectedImportRow != null && !ImportRows.Contains(SelectedImportRow))
            SelectedImportRow = null;
    }

    private void SelectAllSuggested()
    {
        if (!CanSaveImport())
            return;
        foreach (var row in _allImportRows)
            if (row.Status == GogArchiveImportStatus.Suggested && !row.IsManual)
                row.Chosen = true;
    }

    private void ChooseImportProduct()
    {
        if (!CanSaveImport() || _importPreview is not { } preview ||
            SelectedImportRow is not { Status: not GogArchiveImportStatus.Confirmed } row)
            return;
        var input = ImportProductInput.Trim();
        var path = ImportDirectoryInput.Trim();
        var matches = preview.Products.Where(product => product.Id == input || ProductLabel(product) == input ||
            string.Equals(product.Title, input, StringComparison.CurrentCultureIgnoreCase)).Take(2).ToArray();
        var product = matches.Length == 1 ? matches[0] : matches.Length == 0 && GogInstallService.IsArchiveProductId(input)
            ? new GogArchiveProduct(input, $"GOG {input}", null) : null;
        if (product == null || !preview.Directories.ContainsKey(path) ||
            preview.Manifest.Assignments.Any(entry => entry.ProductId == product.Id))
        {
            ImportStatus = GogArchiveStrings.Get("Import.InvalidChoice",
                "Choose a scanned folder and a unique title or product ID with no existing assignment.");
            return;
        }
        row.SetManual(product, path);
        ImportStatus = Format("Import.ManualChoice", "{0} selected for {1}. Save to confirm the assignment.", ProductLabel(product), path);
    }

    private async Task SaveImportAssignmentsAsync(CancellationToken ct)
    {
        if (!CanSaveImport() || _importPreview is not { } preview || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        var root = Root;
        var selected = _allImportRows.Where(row => row.Chosen && row.CanChoose).ToHashSet();
        var choices = selected.Select(row =>
        {
            var product = row.Choice!;
            return new GogArchiveImportChoice(new(product.Id, product.Title == $"GOG {product.Id}" ? null : product.Title,
                row.Path, product.BaseProductId), preview.Directories[row.Path]);
        }).ToArray();
        if (choices.Length == 0)
            return;
        if (choices.Select(choice => choice.Assignment.ProductId).Distinct(StringComparer.Ordinal).Count() != choices.Length)
        {
            ImportStatus = GogArchiveStrings.Get("Import.DuplicateChoice", "Choose one folder per GOG product before saving.");
            return;
        }

        IsPackageBusy = true;
        try
        {
            var prompt = Format("Import.Confirm", "Save {0} selected folder assignments in the archive manifest?", choices.Length);
            if (!await _confirm(prompt) || ct.IsCancellationRequested || _disposed || root != Root)
                return;
            if (!ReferenceEquals(preview, _importPreview) || !Equals(settings, ConfirmedSelectionFor(root)))
                return;
            bool IsCurrent() => ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration);
            var result = await _manifestStore.AddImportAssignmentsAsync(settings, preview.Manifest, choices, IsCurrent, ct);
            if (_disposed || root != Root)
                return;
            if (result.Status != GogArchiveManifestWriteStatus.Saved || result.Snapshot == null)
            {
                ImportStatus = GogArchiveStrings.Get("Write." + result.Status, result.Status.ToString());
                if (result.Status is GogArchiveManifestWriteStatus.Stale or GogArchiveManifestWriteStatus.Uncertain)
                    _importPreview = null;
                return;
            }
            await ReadOverviewAsync(settings, root, CancellationToken.None);
            if (_disposed || root != Root)
                return;
            if (ReferenceEquals(preview, _importPreview) && IsCurrent())
            {
                _importPreview = preview with { Manifest = result.Snapshot };
                _allImportRows = _allImportRows.Select(row => selected.Contains(row) ? row.AsConfirmed() : row).ToArray();
                FilterImportRows();
            }
            ImportStatus = Format("Import.Saved", "{0} folder assignments saved.", choices.Length);
            _inventory.DiscardImportCheckpoint(GogArchiveInventory.ImportCheckpointPath, GogInstallerArchive.GetArchiveRoot(settings));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed && root == Root)
                ImportStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private async Task ResumeImportAsync(CancellationToken ct)
    {
        if (!CanAdopt() || _manifest is not { } manifest || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        if (_inventory.ImportRetryAt(GogArchiveInventory.ImportCheckpointPath) is { } retryAt)
        {
            ImportStatus = Format("ComparisonRetryAfter", "Retry after {0:g}", retryAt.ToLocalTime());
            return;
        }
        var root = Root;
        var account = _inventory.ComparisonAccountGeneration;
        var historical = ImportHistorical;
        IsPackageBusy = true;
        try
        {
            var prompt = Format("Import.ConfirmResume", "Verify installer sets for {0} confirmed assignments? Existing receipts will be checked.",
                manifest.Assignments.Length);
            if (!await _confirm(WithHistoricalConsent(prompt, historical)) || _disposed || ct.IsCancellationRequested || root != Root)
                return;
            if (!ReferenceEquals(account, _inventory.ComparisonAccountGeneration) || !Equals(settings, ConfirmedSelectionFor(root)))
                return;
            await VerifyImportAsync(settings, manifest, manifest.Assignments.Select(entry => entry.ProductId)
                .ToHashSet(StringComparer.Ordinal), root, historical, ct);
        }
        finally { IsPackageBusy = false; }
    }

    private async Task VerifyImportAsync(DownloadSettings settings, GogArchiveManifestSnapshot manifest,
        IReadOnlySet<string> productIds, string root, bool historical, CancellationToken ct)
    {
        ImportResults = [];
        ImportStatus = GogArchiveStrings.Get("Import.Verifying", "Verifying confirmed installer sets…");
        var sets = 0;
        var bytes = 0L;
        var finished = false;
        var scan = new Progress<GogArchiveInventoryProgress>(value =>
        {
            if (Current())
            {
                bytes = Math.Max(bytes, value.BytesRead);
                ShowProgress();
            }
        });
        var items = new Progress<GogArchiveAdoptionItem>(_ =>
        {
            if (Current())
            {
                sets++;
                ShowProgress();
            }
        });
        var result = await _inventory.AdoptAsync(_manifestStore, settings, manifest, null, scan, items, ct,
            importProducts: productIds, includeHistorical: historical);
        finished = true;
        if (_disposed || root != Root)
            return;
        ImportResults = result.Items.Select(item => new ImportResultRow(item)).ToArray();
        await ReadOverviewAsync(settings, root, CancellationToken.None);
        if (_disposed || root != Root)
            return;
        var saved = result.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved);
        var recorded = result.Items.Count(item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded);
        ImportStatus = Format("Import.Result", "{0} recorded · {1} already recorded · {2} require review · {3:N0} bytes read",
            saved, recorded, result.Items.Count - saved - recorded, result.Metrics?.BytesRead ?? bytes);
        if (result.Cancelled)
            ImportStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.") + " · " + ImportStatus;
        if (result.ReadStatus is { } read && read != GogArchiveReadStatus.Available)
            ImportStatus += " · " + GogArchiveStrings.Get("Read." + read, read.ToString());
        if (result.CatalogStatus is { } catalog && catalog != GogArchiveCatalogStatus.Available)
            ImportStatus += " · " + GogArchiveStrings.Get("Catalog." + catalog, catalog.ToString());

        bool Current() => !finished && !_disposed && root == Root && IsPackageBusy && !ct.IsCancellationRequested;
        void ShowProgress() => ImportStatus = Format("Import.VerificationProgress", "{0} sets processed · {1:N0} bytes read", sets, bytes);
    }

    private static string ImportLabel(GogArchiveImportStatus status) => GogArchiveStrings.Get("Import.Status." + status, status.ToString());
    private static string WithHistoricalConsent(string prompt, bool historical) => historical ? prompt + " " +
        GogArchiveStrings.Get("Import.ConfirmHistorical", "Record historical sets with matching receipts under restricted management as well.") : prompt;

    public sealed class ImportRow : ViewModelBase
    {
        private readonly Action _selectionChanged;
        private readonly GogArchiveImportRow _row;
        private string _path;
        private GogArchiveProduct? _manual;
        private bool _chosen;

        internal ImportRow(GogArchiveImportRow row, Action selectionChanged)
        {
            _row = row;
            _selectionChanged = selectionChanged;
            _path = row.Path;
        }

        internal GogArchiveImportStatus Status => _row.Status;
        internal string OriginalPath => _row.Path;
        internal GogArchiveProduct? Choice => _manual ?? (_row.Products.Count == 1 ? _row.Products[0] : null);
        internal bool IsManual => _manual != null;
        public string Path => _path;
        public string ProductId => Choice?.Id ?? string.Empty;
        public string Products => _manual == null ? string.Join(" · ", _row.Products.Select(ProductLabel)) : ProductLabel(_manual);
        public string StatusLabel => IsManual ? GogArchiveStrings.Get("Import.Status.Manual", "Manually chosen") : ImportLabel(Status);
        public bool CanChoose => Status == GogArchiveImportStatus.Suggested || IsManual;
        public bool CanReview => !IsManual && _row.Products.Count > 0 && _row.Reason != GogArchiveImportReason.LeftOpen &&
            Status is GogArchiveImportStatus.Provisional or GogArchiveImportStatus.Ambiguous or GogArchiveImportStatus.NotAssessed;
        public string Reason => _row.Reason == GogArchiveImportReason.None
            ? string.Empty : GogArchiveStrings.Get("Import.Reason." + _row.Reason, _row.Reason.ToString());
        internal bool SameEvidence(GogArchiveImportRow row) => Status == row.Status && _row.Reason == row.Reason &&
            _row.Products.SequenceEqual(row.Products);
        public string Hints => string.Join(" · ", Enum.GetValues<GogArchiveImportHint>()
            .Where(hint => hint != GogArchiveImportHint.None && _row.Hints.HasFlag(hint))
            .Select(hint => GogArchiveStrings.Get("Import.Hint." + hint, hint.ToString())));
        public bool Chosen
        {
            get => _chosen;
            set
            {
                if (SetProperty(ref _chosen, value && CanChoose))
                    _selectionChanged();
            }
        }

        internal void SetManual(GogArchiveProduct product, string path)
        {
            _manual = product;
            _path = path;
            OnPropertyChanged(nameof(Path));
            OnPropertyChanged(nameof(ProductId));
            OnPropertyChanged(nameof(Products));
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(CanChoose));
            Chosen = true;
        }

        internal ImportRow AsConfirmed() => new(_row with
        {
            Path = Path, Status = GogArchiveImportStatus.Confirmed, Products = [Choice!]
        }, _selectionChanged);
    }

    public sealed class ImportResultRow
    {
        internal ImportResultRow(GogArchiveAdoptionItem item)
        {
            Path = item.Source;
            Product = $"GOG {item.ProductId}";
            Status = GogArchiveStrings.Get("Adoption." + item.Status, item.Status.ToString());
            if (item.Evidence is { } evidence)
                Status += " · " + GogArchiveStrings.Get("Evidence." + evidence, evidence.ToString());
        }
        public string Path { get; }
        public string Product { get; }
        public string Status { get; }
    }
}
