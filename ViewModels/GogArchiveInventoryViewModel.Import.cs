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
    private const string OpenImportFilterKey = "Open";
    private GogArchiveImportPreview? _importPreview;
    private IReadOnlyList<ImportRow> _allImportRows = [];
    private IReadOnlyList<ImportRow> _importRows = [];
    private GogArchiveImportResultsViewModel? _lastImportVerification;

    private ImportRow? _selectedImportRow;
    private OverviewFilter? _importFilter;
    private string _importStatus = string.Empty;
    private string _importProductInput = string.Empty;

    private string? _preferredImportPath;
    private GogArchiveVerificationCancellation? _verificationCancellation;

    private void OpenImportFromOverview(string? path = null)
    {
        _preferredImportPath = path ?? (SelectedOverviewProduct is { } current
            ? FindingsFor(current).FirstOrDefault(finding => finding.NeedsAssignment)?.Path : null) ??
            SelectedArchiveFinding?.Path;
        SelectedArchiveTab = 2;
        FilterImportRows();
    }

    public IAsyncRelayCommand FindImportSuggestions { get; private set; } = null!;
    public IAsyncRelayCommand ReviewOpenImports { get; private set; } = null!;
    public IAsyncRelayCommand ContinueImportReview { get; private set; } = null!;
    public IRelayCommand DiscardImportReview { get; private set; } = null!;
    public IRelayCommand SelectAllImportSuggestions { get; private set; } = null!;
    public IRelayCommand UseImportChoice { get; private set; } = null!;
    public IAsyncRelayCommand SaveAndVerifyImport { get; private set; } = null!;
    public IAsyncRelayCommand SaveImportAssignments { get; private set; } = null!;
    public IAsyncRelayCommand ResumeImport { get; private set; } = null!;
    public bool CanOpenImportActions => SaveImportAssignments.CanExecute(null) || ResumeImport.CanExecute(null);

    public IReadOnlyList<OverviewFilter> ImportFilters { get; } =
        new[] { new OverviewFilter(OpenImportFilterKey, GogArchiveStrings.Get("Import.OnlyOpen", "Open assignments only")),
                new OverviewFilter(null, GogArchiveStrings.Get("Import.All", "All suggestions")) }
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
    public GogArchiveImportResultsViewModel? LastImportVerification
    {
        get => _lastImportVerification;
        private set
        {
            if (SetProperty(ref _lastImportVerification, value))
            {
                OnPropertyChanged(nameof(HasImportVerification));
                OnPropertyChanged(nameof(LastImportVerificationSummary));
            }
        }
    }

    public bool HasImportVerification => LastImportVerification != null;
    public string LastImportVerificationSummary => LastImportVerification is { } report
        ? Format("Import.Results.Last", "Last verification · {0}", report.Summary) : string.Empty;
    public string ImportStatus { get => _importStatus; private set => SetProperty(ref _importStatus, value); }

    public string ImportProductInput
    {
        get => _importProductInput;
        set
        {
            if (SetProperty(ref _importProductInput, value ?? string.Empty))
            {
                _importProductSearchPrefilled = false;
                RefreshImportProductOptions();
            }
        }
    }

    public ImportRow? SelectedImportRow
    {
        get => _selectedImportRow;
        set
        {
            if (!SetProperty(ref _selectedImportRow, value))
                return;
            ResetImportPicker();
            RefreshImportPickerCommands();
            RefreshIgnoreCommands();
        }
    }

    private void ConfigureImport()
    {
        FindImportSuggestions = new AsyncRelayCommand(ct => RunImportPreviewAsync(GogArchiveImportAction.Preview, ct), CanReadImport);
        ReviewOpenImports = new AsyncRelayCommand(ct => RunImportPreviewAsync(GogArchiveImportAction.Review, ct),
            () => CanReviewImport() && _allImportRows.Any(row => row.CanReview));
        ContinueImportReview = new AsyncRelayCommand(ct => RunImportPreviewAsync(GogArchiveImportAction.Continue, ct), CanReadImport);
        DiscardImportReview = new RelayCommand(DiscardImport, () => CanReadImport() && !IsDlcLookupRunning &&
            !(_importPreview?.RetryAt > DateTimeOffset.UtcNow));
        SelectAllImportSuggestions = new RelayCommand(SelectAllSuggested, () => CanSaveImport() &&
            _allImportRows.Any(row => row.Status == GogArchiveImportStatus.Suggested && !row.IsManual));
        ConfigureImportPicker();
        ConfigureImportIgnores();
        SaveAndVerifyImport = new AsyncRelayCommand(ct => SaveImportAssignmentsAsync(verify: true, ct), CanSaveChosenImport);
        SaveImportAssignments = new AsyncRelayCommand(ct => SaveImportAssignmentsAsync(verify: false, ct), CanSaveChosenImport);
        ResumeImport = new AsyncRelayCommand(ct => ResumeImportAsync(ct), CanResumeVerification);
        SaveImportAssignments.CanExecuteChanged += (_, _) => OnPropertyChanged(nameof(CanOpenImportActions));
        ResumeImport.CanExecuteChanged += (_, _) => OnPropertyChanged(nameof(CanOpenImportActions));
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

    internal Task[] CancelImportWorkForClose(bool includeApprovals = false)
    {
        _verificationCancellation?.Record(GogArchiveVerificationCancellationReason.WindowClosing);
        var commands = new[] { FindImportSuggestions, ReviewOpenImports, ContinueImportReview,
            ResolveImportTitle, ResolveImportDlcs, SaveAndVerifyImport, SaveImportAssignments, ResumeImport,
            IgnoreSelectedImports, RestoreIgnoredImports, CompareProductInstallers, VerifySelectedInstaller, RunLocalArchiveCheck,
            OpenIgnoredInventory, RefreshIgnoredInventory, ReleaseIgnoredSelection, OpenIgnoredFolder, IgnoreArchiveFinding, IgnoreProductFinding };
        if (includeApprovals)
            commands = [.. commands, RevokeOriginal];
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

    private bool CanSaveChosenImport() => CanSaveImport() && _allImportRows.Any(row => row.Chosen && row.CanChoose);

    private void RefreshSaveImportCommands()
    {
        SaveAndVerifyImport.NotifyCanExecuteChanged();
        SaveImportAssignments.NotifyCanExecuteChanged();
    }

    private void ImportSelectionChanged()
    {
        RefreshSaveImportCommands();
        RefreshIgnoreCommands();
    }

    private void RefreshImportCommands()
    {
        FindImportSuggestions.NotifyCanExecuteChanged();
        ReviewOpenImports.NotifyCanExecuteChanged();
        ContinueImportReview.NotifyCanExecuteChanged();
        DiscardImportReview.NotifyCanExecuteChanged();
        SelectAllImportSuggestions.NotifyCanExecuteChanged();
        RefreshImportPickerCommands();
        RefreshSaveImportCommands();
        RefreshIgnoreCommands();
        ResumeImport.NotifyCanExecuteChanged();
    }

    private void ResetImportPreview()
    {
        _importPreview = null;
        _incompleteDlcLookups.Clear();
        ResolveImportDlcs.Cancel();
        _allImportRows = [];
        _ignoredDrafts.Clear();
        UpdateIgnoredImportRows(_manifest);
        FilterImportRows();
        SelectedImportRow = null;
        ImportStatus = string.Empty;
        RefreshImportCommands();
    }

    private void InvalidateImportPreview()
    {
        if (LastImportVerification is { } report && !ReferenceEquals(report.Account, _inventory.ComparisonAccountGeneration))
            LastImportVerification = null;
        if (_importPreview is not { } preview || ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration))
            return;
        ResetImportPreview();
        ImportStatus = GogArchiveStrings.Get("Import.AccountChanged", "The GOG account changed. Find suggestions again.");
    }

    private async Task RunImportPreviewAsync(GogArchiveImportAction work, CancellationToken ct)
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
            _ignoredDrafts.Clear();
            UpdateIgnoredImportRows(preview.Manifest);
            _allImportRows = preview.Rows.Select(row =>
            {
                var result = new ImportRow(row, ImportColumns, ImportSelectionChanged, preview.Manifest);
                if (previous != null && previous.Manifest.Status == preview.Manifest.Status &&
                    previous.Manifest.Assignments.SequenceEqual(preview.Manifest.Assignments) &&
                    ReferenceEquals(previous.AccountGeneration, preview.AccountGeneration))
                {
                    var old = priorRows[row.Path].FirstOrDefault(candidate => candidate.SameEvidence(row));
                    if (old?.Choice is { } choice && old.IsManual && preview.Directories.TryGetValue(old.Path, out var current) &&
                        previous.Directories.TryGetValue(old.Path, out var original) && current == original)
                    {
                        if (old.Remove)
                            result.SetRemoval();
                        else
                            result.SetManual(choice, old.Path);
                        result.Chosen = old.Chosen;
                    }
                    else if (old?.Chosen == true)
                        result.Chosen = true;
                }
                return result;
            }).ToArray();
            FilterImportRows();
            RefreshImportProductOptions();
            var counts = preview.Rows.ToLookup(row => row.Status);
            ImportStatus = Format("Import.PreviewSummary", "{0} suggested · {1} ambiguous · {2} unknown · {3} conflicts · {4} confirmed · {5} not assessed",
                counts[GogArchiveImportStatus.Suggested].Count(), counts[GogArchiveImportStatus.Ambiguous].Count(),
                counts[GogArchiveImportStatus.Unknown].Count(), counts[GogArchiveImportStatus.Conflict].Count(),
                counts[GogArchiveImportStatus.Confirmed].Count(), counts[GogArchiveImportStatus.NotAssessed].Count());
            ImportStatus += " · " + Format("Import.PreviewCounts",
                "{0} folders read · {1} result folders · {2} product rows · {3} provisional · {4} HTTP requests ({5} responses)",
                preview.Metrics.Directories, preview.Rows.Select(row => row.Installer?.Reference.Directory ?? row.Path)
                    .Distinct(FileSystemPathIdentity.Comparer).Count(),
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
                ImportStatus += " · " + GogArchiveStrings.Get("Import.ReadOnly", "You can try assignments here. Saving requires a confirmed archive.");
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
        ImportRows = _allImportRows.Where(row => key switch
        {
            null => true,
            OpenImportFilterKey => row.Status != GogArchiveImportStatus.Confirmed,
            _ => row.Status.ToString() == key
        })
            .Concat(ShowIgnoredImportRows ? _ignoredImportRows : []).ToArray();
        if (SelectedImportRow != null && !ImportRows.Contains(SelectedImportRow))
            SelectedImportRow = null;
        if (_preferredImportPath is { } path && (_allImportRows.FirstOrDefault(row => row.OriginalPath == path) ??
            _allImportRows.FirstOrDefault(row => GogArchiveManifestStore.ContainsDirectory(row.SourceFolder, path) &&
                row.LocalFileName == System.IO.Path.GetFileName(path))) is { } preferred)
        {
            if (!ImportRows.Contains(preferred))
            {
                ImportFilter = ImportFilters.First(filter => filter.Key == null);
                return;
            }
            _preferredImportPath = null;
            SelectedImportRow = preferred;
        }
        RefreshIgnoreCommands();
    }

    private void SelectAllSuggested()
    {
        if (!CanSaveImport())
            return;
        foreach (var row in _allImportRows)
            if (row.Status == GogArchiveImportStatus.Suggested && !row.IsManual)
                row.Chosen = true;
    }

    private async Task SaveImportAssignmentsAsync(bool verify, CancellationToken ct)
    {
        if (!CanSaveImport() || _importPreview is not { } preview || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        var root = Root;
        var selected = _allImportRows.Where(row => row.Chosen && row.CanChoose).ToHashSet();
        var choices = selected.Select(row =>
        {
            var product = row.Choice!;
            return new GogArchiveImportChoice(new(product.Id, product.HasKnownTitle ? product.Title : null,
                row.Path, product.BaseProductId), preview.Directories.TryGetValue(row.Path, out var identity) ? identity : null,
                row.Installer, row.PreviousProductId, row.Remove);
        }).ToArray();
        if (choices.Length == 0)
            return;
        var installers = verify ? choices.Where(choice => !choice.Remove).ToLookup(choice => choice.Assignment.ProductId,
            choice => choice.Installer?.Reference, StringComparer.Ordinal) : null;

        IsPackageBusy = true;
        try
        {
            var prompt = installers is { Count: > 0 }
                ? Format("Import.ConfirmSaveAndVerify",
                    "Save {0} selected assignment changes, then verify the affected installers and take over the sets that pass? Historical sets with matching evidence are recorded under restricted management.",
                    choices.Length)
                : Format("Import.Confirm", "Apply {0} selected assignment changes to the archive manifest?", choices.Length);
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
                var selectedRow = SelectedImportRow;
                _allImportRows = _allImportRows.Select(row => selected.Contains(row) ? row.AfterSave(result.Snapshot) : row).ToArray();
                FilterImportRows();
                if (selectedRow?.Installer is { } installer)
                    SelectedImportRow = ImportRows.FirstOrDefault(row => row.Installer?.Reference == installer.Reference);
            }
            var saved = Format("Import.Saved", "{0} folder assignments saved.", choices.Length);
            ImportStatus = saved;
            if (installers is not { Count: > 0 })
                return;
            if (ct.IsCancellationRequested)
                ImportStatus += " · " + GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
            else if (!IsCurrent() || !Equals(settings, ConfirmedSelectionFor(root)))
                ImportStatus += " · " + GogArchiveStrings.Get("Import.VerifyTargetChanged",
                    "Verification was not started because the archive or GOG account changed.");
            else if (!ShowImportVerificationRetry(saved))
                await VerifyImportAsync(settings, result.Snapshot, installers.Select(group => group.Key).ToHashSet(StringComparer.Ordinal),
                    root, preview.AccountGeneration, ct, installers, saved);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed && root == Root)
                ImportStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private bool CanResumeVerification() => !IsTargetLocked &&
        _manifest is { Status: GogArchiveManifestStatus.Ready, Assignments.Length: > 0 };

    private async Task ResumeImportAsync(CancellationToken ct, string? scopedProduct = null,
        GogArchiveInstallerReference? scopedInstaller = null)
    {
        if (!CanResumeVerification() || _manifest is not { } manifest || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        var root = Root;
        var account = _inventory.ComparisonAccountGeneration;
        var productId = scopedProduct ?? (IsArchiveHome && SelectedCanVerify ? SelectedOverviewProduct?.Id : null);
        string? unscanned = null;
        if (scopedProduct == null)
            SelectedArchiveTab = 2;
        IsPackageBusy = true;
        try
        {
            var checking = GogArchiveStrings.Get("Import.CheckPending", "Checking for pending installer sets…");
            if (scopedProduct == null)
                ImportStatus = checking;
            else
                OverviewStatus = checking;
            var pending = await _inventory.FindPendingVerificationAsync(_manifestStore, settings, manifest, productId, ct);
            if (_disposed || ct.IsCancellationRequested || root != Root)
                return;
            if (scopedInstaller == null && pending.Status == GogArchiveLocalStatus.Complete && pending.Sets.Count == 0 &&
                scopedProduct != null && _overview?.Receipts.Any(receipt => receipt.Assignment.ProductId == scopedProduct) == true)
            {
                if (!ReferenceEquals(account, _inventory.ComparisonAccountGeneration))
                {
                    OverviewStatus = GogArchiveStrings.Get("Catalog.AccountChanged", "The GOG account changed.");
                    return;
                }
                IsPackageBusy = false;
                await CheckArchiveProductAsync(scopedProduct, ct);
                return;
            }
            if (scopedProduct != null)
            {
                OverviewStatus = string.Empty;
                SelectedArchiveTab = 2;
            }
            if (pending.Status is not (GogArchiveLocalStatus.Complete or GogArchiveLocalStatus.Partial))
            {
                ImportStatus = pending.Status switch
                {
                    GogArchiveLocalStatus.Busy => GogArchiveStrings.Get("Integrity.Status.Busy", "Another archive operation is in progress."),
                    GogArchiveLocalStatus.Changed => GogArchiveStrings.Get("Integrity.Status.Changed", "The archive changed during the check."),
                    _ => GogArchiveStrings.Get("Import.CheckPendingFailed", "The pending installer sets could not be determined. Check that the archive is available.")
                };
                return;
            }
            if (pending.Status == GogArchiveLocalStatus.Partial)
                unscanned = Format("Import.PendingPartial", "Local check incomplete. Skipped paths ({0})", pending.Unscanned.Count) +
                    Environment.NewLine + string.Join(Environment.NewLine, pending.Unscanned.Select(gap =>
                        gap.Path + " · " + GogArchiveStrings.Get("Import.ScanGap." + gap.Reason, gap.Reason.ToString())));
            var installers = scopedInstaller == null ? pending.Installers : pending.Installers.SelectMany(group =>
                group.Where(reference => reference == scopedInstaller).Select(reference => (group.Key, Reference: reference)))
                .ToLookup(item => item.Key, item => item.Reference, StringComparer.Ordinal);
            var sets = scopedInstaller == null ? pending.Sets : pending.Sets.Where(reference => reference == scopedInstaller).ToArray();
            if (sets.Count == 0 || installers.Count == 0)
            {
                ImportStatus = unscanned ?? GogArchiveStrings.Get("Import.NoPending", "No installer verifications are pending.");
                return;
            }
            if (ShowImportVerificationRetry(unscanned))
                return;
            var prompt = Format("Import.ConfirmResume",
                "Verify pending installer sets ({0}) and take over the sets that pass? Historical sets with matching evidence are recorded under restricted management.",
                sets.Count);
            prompt += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, sets.Select(reference =>
                reference.Directory == "." ? reference.FileName : reference.Directory + "/" + reference.FileName));
            var confirmed = await _confirm(JoinVerificationStatus(unscanned, prompt));
            if (_disposed || ct.IsCancellationRequested || root != Root)
                return;
            if (!confirmed)
            {
                ImportStatus = unscanned ?? string.Empty;
                return;
            }
            if (_inventory.ResolveImportVerificationAccount(account) == null)
            {
                ImportStatus = JoinVerificationStatus(GogArchiveStrings.Get("Catalog.AccountChanged", "The GOG account changed."), unscanned);
                return;
            }
            if (!Equals(settings, ConfirmedSelectionFor(root)))
                return;
            await VerifyImportAsync(settings, manifest, installers.Select(group => group.Key).ToHashSet(StringComparer.Ordinal),
                root, account, ct, installers, unchanged: scopedInstaller == null ? pending.Unchanged : [], unscanned: unscanned);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed && root == Root)
            {
                var cancelled = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
                if (scopedProduct != null && IsArchiveHome)
                    OverviewStatus = cancelled;
                else
                    ImportStatus = JoinVerificationStatus(cancelled, unscanned);
            }
        }
        finally { IsPackageBusy = false; }
    }

    private bool ShowImportVerificationRetry(string? saved = null)
    {
        if (_inventory.ImportRetryAt(GogArchiveInventory.ImportCheckpointPath) is not { } retryAt)
            return false;
        ImportStatus = (saved == null ? string.Empty : saved + " · ") +
            Format("ComparisonRetryAfter", "Retry after {0:g}", retryAt.ToLocalTime());
        return true;
    }

    private async Task VerifyImportAsync(DownloadSettings settings, GogArchiveManifestSnapshot manifest,
        IReadOnlySet<string> productIds, string root, object account, CancellationToken ct,
        ILookup<string, GogArchiveInstallerReference?>? installers = null, string? savedAssignments = null,
        IReadOnlyList<GogArchivePackageReceipt>? unchanged = null, string? unscanned = null)
    {
        var prefix = savedAssignments == null ? string.Empty : savedAssignments + " · ";
        ImportStatus = JoinVerificationStatus(prefix + GogArchiveStrings.Get("Import.Verifying", "Verifying confirmed installer sets…"), unscanned);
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
        var cancellation = new GogArchiveVerificationCancellation(ct);
        _verificationCancellation = cancellation;
        GogArchiveAdoptionResult result;
        try
        {
            result = await _inventory.AdoptAsync(_manifestStore, settings, manifest, null, scan, items, ct,
                importProducts: productIds, includeHistorical: true, importInstallers: installers, expectedAccount: account,
                cancellation: cancellation, unchanged: unchanged);
        }
        finally
        {
            finished = true;
            _verificationCancellation = null;
        }
        if (_disposed || root != Root)
            return;
        await ReadOverviewAsync(settings, root, CancellationToken.None);
        if (_disposed || root != Root)
            return;
        if (result.CatalogStatus == GogArchiveCatalogStatus.AccountChanged ||
            _inventory.ResolveImportVerificationAccount(account) is not { } currentAccount)
        {
            ImportStatus = JoinVerificationStatus(prefix + GogArchiveStrings.Get("Catalog.AccountChanged", "The GOG account changed."), unscanned);
            return;
        }
        LastImportVerification = new(result, FormatInstallerSize(result.Metrics?.BytesRead ?? bytes, includeExactBytes: false),
            currentAccount, unscanned);
        ImportStatus = JoinVerificationStatus(savedAssignments, unscanned);

        bool Current() => !finished && !_disposed && root == Root && IsPackageBusy && !ct.IsCancellationRequested;
        void ShowProgress() => ImportStatus = JoinVerificationStatus(prefix +
            Format("Import.VerificationProgress", "{0} sets processed · {1} read", sets,
                FormatInstallerSize(bytes, includeExactBytes: false)), unscanned);
    }

    private static string JoinVerificationStatus(string? first, string? second) =>
        string.IsNullOrEmpty(first) ? second ?? string.Empty :
        string.IsNullOrEmpty(second) ? first : first + Environment.NewLine + second;

    private static string ImportLabel(GogArchiveImportStatus status) => GogArchiveStrings.Get("Import.Status." + status, status.ToString());

    private static string DescribeAdoptionResult(GogArchiveAdoptionItem item)
    {
        var status = GogArchiveImportResultsViewModel.DescribeStatus(item);
        var findings = GogArchiveImportResultsViewModel.DescribeFindings(item);
        return findings.Length == 0 ? status : status + Environment.NewLine + findings;
    }

    public sealed class ImportRow : ViewModelBase
    {
        private readonly Action _selectionChanged;
        private readonly GogArchiveImportRow _row;
        private string _path;
        private GogArchiveProduct? _manual;
        private bool _chosen;

        internal ImportRow(GogArchiveImportRow row, ImportColumnLayout columns, Action selectionChanged,
            GogArchiveManifestSnapshot manifest, bool isIgnored = false)
        {
            _row = row;
            Columns = columns;
            _selectionChanged = selectionChanged;
            _path = row.Path;
            IsIgnored = isIgnored;
            if (row.Installer is { } installer && row.Status == GogArchiveImportStatus.Confirmed)
                PreviousProductId = manifest.Assignments.FirstOrDefault(entry =>
                    entry.BoundInstallers.Contains(installer.Reference))?.ProductId;
        }

        public ImportColumnLayout Columns { get; }
        internal GogArchiveImportStatus Status => _row.Status;
        internal GogArchiveImportRow Evidence => _row;
        internal string OriginalPath => _row.Path;
        internal GogArchiveLocalInstallerSet? Installer => _row.Installer;
        internal IReadOnlyList<GogArchiveProduct> Candidates => _row.Products;
        internal GogArchiveProduct? Choice => _manual ?? (_row.Products.Count == 1 ? _row.Products[0] : null);
        internal bool IsManual => _manual != null || Remove;
        internal string? PreviousProductId { get; }
        internal bool Remove { get; private set; }
        public string Path => _path;
        public string SourceFolder => Installer?.Reference.Directory ?? Path;
        public string LocalFileName => Installer?.Reference.FileName ?? string.Empty;
        internal bool IsIgnored { get; }
        internal bool CanIgnore => !IsIgnored && GogArchiveManifestStore.CanIgnoreImportRow(_row);
        public string LocalInstaller => Installer is { Files.Count: > 1 } set
            ? Format("Import.FileCount", "{0} ({1} files)", LocalFileName, set.Files.Count) : LocalFileName;
        public string LocalFiles => Installer == null ? string.Empty : string.Join(Environment.NewLine, Installer.Files);
        public string Products => Remove ? string.Empty : string.Join(" · ", _manual == null ? _row.Products.Select(item => item.Title) : [_manual.Title]);
        public bool HasCandidates => Candidates.Count != 0;
        public string CandidateDetails => string.Join(Environment.NewLine, Candidates.Select(ProductLabel));
        public string InstallerKind => ImportProductKind(Remove ? null : Choice);
        public string StatusLabel => IsIgnored ? GogArchiveStrings.Get("Import.Status.Ignored", "Ignored") :
            Remove ? GogArchiveStrings.Get("Import.Status.Remove", "Removal pending") :
            IsManual ? GogArchiveStrings.Get("Import.Status.Manual", "Manually chosen") : ImportLabel(Status);
        public bool CanChoose => Status == GogArchiveImportStatus.Suggested || IsManual;
        public bool CanMark => CanChoose || CanIgnore || IsIgnored;
        public bool CanReview => !IsIgnored && !IsManual && (_row.Products.Count > 0 || _row.ReviewProductId != null) &&
            Status is GogArchiveImportStatus.Provisional or GogArchiveImportStatus.Ambiguous or GogArchiveImportStatus.NotAssessed;
        public string Reason => IsIgnored ? string.Empty : Installer is { PrimaryIdentity: null }
            ? GogArchiveStrings.Get("Import.FileMissing", "The recorded installer file is missing.")
            : Installer is { HasNumberingGap: true } ? GogArchiveStrings.IncompleteInstallerParts
            : _row.Reason == GogArchiveImportReason.None ? string.Empty
                : GogArchiveStrings.Get("Import.Reason." + _row.Reason, _row.Reason.ToString());
        internal bool SameEvidence(GogArchiveImportRow row) => Status == row.Status && _row.Reason == row.Reason &&
            _row.Installer?.Reference == row.Installer?.Reference &&
            _row.Installer?.PrimaryIdentity == row.Installer?.PrimaryIdentity && _row.Products.SequenceEqual(row.Products);
        public string Hints => string.Join(" · ", Enum.GetValues<GogArchiveImportHint>()
            .Where(hint => hint != GogArchiveImportHint.None && _row.Hints.HasFlag(hint))
            .Select(hint => GogArchiveStrings.Get("Import.Hint." + hint, hint.ToString())));
        public bool Chosen
        {
            get => _chosen;
            set
            {
                if (SetProperty(ref _chosen, value && CanMark))
                    _selectionChanged();
            }
        }

        internal void SetManual(GogArchiveProduct product, string path)
        {
            _manual = product;
            _path = path;
            Remove = false;
            ShowChoice();
        }

        internal void ClearManual()
        {
            _manual = null;
            _path = _row.Path;
            Remove = false;
            ShowChoice();
            Chosen = false;
        }

        internal void SetRemoval()
        {
            _manual = null;
            _path = _row.Path;
            Remove = true;
            ShowChoice();
        }

        private void ShowChoice()
        {
            OnPropertyChanged(nameof(Path));
            OnPropertyChanged(nameof(Products));
            OnPropertyChanged(nameof(InstallerKind));
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(CanChoose));
            OnPropertyChanged(nameof(CanMark));
            Chosen = true;
        }

        internal ImportRow AfterSave(GogArchiveManifestSnapshot manifest) => new(_row with
        {
            Path = Path,
            Status = Remove ? GogArchiveImportStatus.NotAssessed : GogArchiveImportStatus.Confirmed,
            Products = Remove ? [] : [Choice!],
            Hints = GogArchiveImportHint.None,
            Reason = GogArchiveImportReason.None
        }, Columns, _selectionChanged, manifest);
    }

}
