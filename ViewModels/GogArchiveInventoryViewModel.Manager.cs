using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private readonly HashSet<string> _expandedFamilies = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedFilteredFamilies = new(StringComparer.Ordinal);
    private IReadOnlyList<ArchiveTableRow> _archiveRows = [];
    private ArchiveTableRow? _selectedArchiveRow;
    private bool _updatingArchiveRows;
    private GogArchiveOfferSnapshot? _knownUpdates;
    private ILookup<string?, GogArchiveLocalFinding> _localByProduct = Array.Empty<GogArchiveLocalFinding>()
        .ToLookup(finding => (string?)finding.Path, StringComparer.Ordinal);
    private IReadOnlyList<ArchiveFindingRow> _unassignedArchiveFindings = [], _archiveProblems = [];
    private IReadOnlyList<ArchiveFindingRow> _selectedLocalFindings = [];
    private ArchiveFindingRow? _selectedArchiveFinding, _selectedProductFinding;

    public IRelayCommand BackToArchive { get; private set; } = null!;
    public IRelayCommand DownloadInstaller { get; private set; } = null!;
    public IRelayCommand<ArchiveTableRow> DownloadProductInstaller { get; private set; } = null!;
    public IAsyncRelayCommand<ArchiveTableRow> CompareProductInstallers { get; private set; } = null!;
    public IRelayCommand ToggleDlcGroup { get; private set; } = null!;
    public IAsyncRelayCommand RunLocalArchiveCheck { get; private set; } = null!;
    public IRelayCommand CancelLocalArchiveCheck { get; private set; } = null!;
    public IAsyncRelayCommand VerifySelectedInstaller { get; private set; } = null!;
    public IAsyncRelayCommand InvestigateInstaller { get; private set; } = null!;
    public IRelayCommand ReviewArchiveFinding { get; private set; } = null!;
    public IRelayCommand ReviewProductFinding { get; private set; } = null!;
    public ImportColumnLayout ArchiveColumns { get; } = new() { Status = new(1.6, GridUnitType.Star) };
    public bool IsArchiveHome => SelectedArchiveTab == 0;
    private int _selectedArchiveTab;
    public int SelectedArchiveTab
    {
        get => _selectedArchiveTab;
        set { if (SetProperty(ref _selectedArchiveTab, value)) RefreshArchiveNavigation(); }
    }
    public bool IsImportPage => SelectedArchiveTab == 2;
    public bool IsRecoveryPage => SelectedArchiveTab == 5;
    public bool ShowInitialArchiveLoading => IsArchiveHome && !_archiveOverviewLoaded;
    public bool ShowArchiveStatus => _archiveOverviewLoaded && !ShowArchiveTable;
    public bool ShowArchiveTable => _overview?.Manifest.Status == GogArchiveManifestStatus.Ready;
    public string ArchiveStatusTitle => _overview is { Manifest.Status: GogArchiveManifestStatus.Missing, RequiresRecovery: false }
        ? GogArchiveStrings.SetupTitle : DownloadStrings.Archive;
    public bool CanReloadUnavailableArchive => _overview?.Manifest.Status is GogArchiveManifestStatus.VolumeMissing or
        GogArchiveManifestStatus.VolumeDifferent or GogArchiveManifestStatus.Unavailable;
    public int RegisteredArchiveProducts => _overview?.Manifest.Status == GogArchiveManifestStatus.Ready
        ? _overview.Manifest.Assignments.Length : 0;
    private int _knownArchiveUpdateCount, _affectedArchiveProductCount;
    private bool _hasKnownArchiveStatus, _hasComparedArchiveOffers;
    public int KnownArchiveUpdates => _knownArchiveUpdateCount;
    public int AffectedArchiveProducts => _affectedArchiveProductCount;
    public int UnassignedInstallerCount => UnassignedArchiveFindings.Count;
    public int ArchiveProblemCount => ArchiveProblems.Count;
    public int MatchingArchiveProducts => OverviewProducts.Count(row => row.Registered);
    public string ArchiveTotals => Format("Manager.RegisteredTotal", "Registered products {0:N0}", RegisteredArchiveProducts + ItchArchiveProducts + _localProducts.Count) + " · " +
        (_hasKnownArchiveStatus
            ? Format("Manager.UpdatesKnown", "Known installer variant updates {0:N0}", KnownArchiveUpdates)
            : GogArchiveStrings.Get("Manager.UpdatesUnknown", "Installer variant updates not checked")) + (ItchArchiveProducts > 0 ? " · itch.io " + ItchUpdateSummary : "");
    public string LocalTotals => LocalArchive != null || AffectedArchiveProducts != 0 || ArchiveProblemCount != 0
        ? Format(LocalArchive != null ? "Manager.FindingTotals" : "Manager.MetadataTotals",
            LocalArchive != null ? "Affected products {0:N0} · Unassigned sets or files {1:N0} · Archive-wide issues {2:N0}" :
                "Metadata findings · Affected products {0:N0} · Archive-wide issues {2:N0}",
            AffectedArchiveProducts, UnassignedInstallerCount, ArchiveProblemCount)
        : string.Empty;
    internal int MatchingGameArchiveProducts => (ShowArchiveTable && IncludesSource(GameArchiveSource.Gog)
        ? MatchingArchiveProducts : _matchingHistoricalGogProducts) +
        GameArchiveRows.Count(row => row.Key.Source != GameArchiveSource.Gog);
    public string ArchiveFilterTotal => Format("Manager.FilterTotal", "Matching products {0:N0}", MatchingGameArchiveProducts);
    public bool ShowArchiveFilterTotal => HasArchiveFilters || ArchiveSourceFilter?.Key != null;
    public string ArchiveCleanupPolicy => GogArchiveStrings.DescribeRetention(_settings());

    internal void RefreshArchiveCleanupPolicy() => OnPropertyChanged(nameof(ArchiveCleanupPolicy));
    public string ArchiveSetupError => _overview?.Manifest is
        { Status: not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing or GogArchiveManifestStatus.Unconfirmed) } manifest
        ? Describe(manifest) : string.Empty;
    public string ArchiveSetupNotice => _overview?.RequiresRecovery == true
        ? GogArchiveStrings.Get("Manager.PreviousArchive", "Package receipts exist without a manifest. Restore the archive metadata to continue.")
        : _overview?.Manifest.Status switch
        {
            GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing =>
                GogArchiveStrings.Get("Manager.Setup", "Import installers already on disk or download installers from your GOG account."),
            GogArchiveManifestStatus.VolumeMissing or GogArchiveManifestStatus.VolumeDifferent =>
                GogArchiveStrings.Get("Manager.Reconnect", "Connect the confirmed archive drive. The overview will be available after reloading."),
            GogArchiveManifestStatus.Unavailable =>
                GogArchiveStrings.Get("Manager.RetryAccess", "Check that the archive folder is accessible and reload the overview."),
            GogArchiveManifestStatus.Recoverable or GogArchiveManifestStatus.Damaged or GogArchiveManifestStatus.Conflict or
                GogArchiveManifestStatus.ArchiveMismatch or GogArchiveManifestStatus.UnsupportedVersion =>
                GogArchiveStrings.Get("Manager.RecoverFirst", "Review the archive metadata and the available recovery options."),
            _ => GogArchiveStrings.Get("Manager.Configure", "Configure and confirm the archive folder in Download settings.")
        };

    public IReadOnlyList<ArchiveTableRow> ArchiveRows
    {
        get => _archiveRows;
        private set => SetProperty(ref _archiveRows, value);
    }

    public ArchiveTableRow? SelectedArchiveRow
    {
        get => _selectedArchiveRow;
        set
        {
            if (_updatingArchiveRows || value != null && !ArchiveRows.Contains(value) || !SetProperty(ref _selectedArchiveRow, value))
                return;
            var product = value is { Product.Registered: true } ? value.Product : null;
            if (ReferenceEquals(product, SelectedOverviewProduct))
            {
                UpdateInstallerSets(SelectedOverviewGeneration?.Key);
                RefreshLocalProduct();
            }
            else SelectedOverviewProduct = product;
        }
    }

    public string SelectedLocalStatus => SelectedOverviewProduct is { } row ? DescribeLocalState(row) : string.Empty;
    public string SelectedProof => SelectedOverviewProduct is not { } row ? string.Empty :
        ProofStatus(row);
    public IReadOnlyList<ArchiveFindingRow> SelectedLocalFindings => _selectedLocalFindings;
    public bool HasSelectedLocalFindings => _selectedLocalFindings.Count != 0;
    public IReadOnlyList<ArchiveFindingRow> UnassignedArchiveFindings => _unassignedArchiveFindings;
    public IReadOnlyList<ArchiveFindingRow> ArchiveProblems => _archiveProblems;
    public bool HasUnassignedArchiveFindings => UnassignedInstallerCount != 0 || ArchiveProblemCount != 0;
    public bool HasUnassignedInstallers => UnassignedInstallerCount != 0;
    public bool HasArchiveProblems => ArchiveProblemCount != 0;
    public ArchiveFindingRow? SelectedArchiveFinding
    {
        get => _selectedArchiveFinding;
        set
        {
            if (SetProperty(ref _selectedArchiveFinding, value))
            {
                OnPropertyChanged(nameof(CanReviewUnassignedArchive));
                RefreshIgnoredCommands();
            }
        }
    }
    public ArchiveFindingRow? SelectedProductFinding
    {
        get => _selectedProductFinding;
        set
        {
            if (SetProperty(ref _selectedProductFinding, value))
                RefreshFindingActions();
        }
    }
    public bool SelectedNeedsImport => SelectedProductFinding?.Finding is { Kind: GogArchiveLocalFindingKind.InstallerCandidate,
        NeedsAssignment: true };
    public bool SelectedCanVerify => SelectedProductFinding?.Finding is { Kind: GogArchiveLocalFindingKind.InstallerCandidate,
        NeedsAssignment: false, Installer: not { HasNumberingGap: true } };
    public bool SelectedCanInvestigate => ReceiptForFinding() != null;
    private GogArchiveComparison? DisplayedComparison =>
        _lastComparison is { } comparison && ReferenceEquals(comparison.AccountGeneration, _inventory.ComparisonAccountGeneration)
            ? comparison : CurrentArchiveUpdates;

    private GogArchiveComparison? CurrentArchiveUpdates => FindKnownArchiveComparison(_overview, ConfirmedSelectionFor(Root));

    private GogArchiveComparison? FindKnownArchiveComparison(GogArchiveOverview? current, DownloadSettings? settings) =>
        _knownUpdates is { } snapshot && current != null &&
        ReferenceEquals(snapshot.Comparison.AccountGeneration, _inventory.ComparisonAccountGeneration) &&
        snapshot.Settings == settings && snapshot.Overview.SameObservedMetadata(current, includeDirectoryStamps: false)
            ? snapshot.Comparison : null;

    private void ConfigureArchiveManager(Action<string?, GogArchiveOfferSnapshot?>? download)
    {
        InitializeArchiveUpdates();
        ConfigureIgnoredInventory();
        RunLocalArchiveCheck = new AsyncRelayCommand(RunLocalArchiveCheckAsync, () => !_disposed && !IsTargetLocked &&
            _libraryHealth != null && LatestLocalAttempt?.Status != GogArchiveLocalStatus.Running &&
            ConfirmedSelectionFor(Root) is { } selection && GogArchiveTarget.Capture(selection).IsConfirmed);
        CancelLocalArchiveCheck = new RelayCommand(RunLocalArchiveCheck.Cancel);
        VerifySelectedInstaller = new AsyncRelayCommand(ct =>
            SelectedProductFinding?.Finding is { Assignment: { } owner } finding && SelectedCanVerify
                ? ResumeImportAsync(ct, owner.ProductId, ReferenceForFinding(finding)) : Task.CompletedTask,
            () => SelectedCanVerify && CanResumeVerification());
        InvestigateInstaller = new AsyncRelayCommand(async () =>
        {
            if (ReceiptForFinding() is { } generation)
            {
                SelectedOverviewGeneration = generation;
                await CheckInstallerIntegrity.ExecuteAsync(null);
            }
        }, () => SelectedCanInvestigate && CanCheckIntegrity());
        ReviewArchiveFinding = new RelayCommand(() => OpenImportFromOverview(SelectedArchiveFinding?.Path));
        ReviewProductFinding = new RelayCommand(() => OpenImportFromOverview(SelectedProductFinding?.Path));
        BackToArchive = new AsyncRelayCommand(async () =>
        {
            var wasIgnored = IsIgnoredPage;
            SelectedArchiveTab = 0;
            if (wasIgnored) return;
            if (LoadAssignments.IsRunning && LoadAssignments.ExecutionTask is { } pending) await pending;
            else if (LoadAssignments.CanExecute(null)) await LoadAssignments.ExecuteAsync(null);
        }, () => IsIgnoredPage ? !IsTargetLocked : !IsImportPage || !SaveAndVerifyImport.IsRunning && !SaveImportAssignments.IsRunning);
        SaveAndVerifyImport.PropertyChanged += (_, _) => BackToArchive.NotifyCanExecuteChanged();
        SaveImportAssignments.PropertyChanged += (_, _) => BackToArchive.NotifyCanExecuteChanged();
        void Download(string? productId)
        {
            var known = _lastComparison is { } comparison && _overview is { } overview &&
                ConfirmedSelectionFor(Root) is { } settings ? new GogArchiveOfferSnapshot(settings, overview, comparison) : _knownUpdates;
            download?.Invoke(productId, known);
        }
        DownloadInstaller = new RelayCommand(() => Download(SelectedArchiveRow?.Product.Id), () => download != null && CanCheckArchive());
        DownloadProductInstaller = new RelayCommand<ArchiveTableRow>(row =>
        {
            if (CanDownloadProduct(row))
                Download(row!.Product.Id);
        }, CanDownloadProduct);
        CompareProductInstallers = new AsyncRelayCommand<ArchiveTableRow>((row, ct) =>
            row != null && CanManageProductFolder(row) ? ResumeImportAsync(ct, row.Product.Id) : Task.CompletedTask,
            row => CanManageProductFolder(row) && CanResumeVerification());
        ToggleDlcGroup = new RelayCommand<ArchiveTableRow>(row =>
        {
            if (row?.HasChildren != true || !GameArchiveRows.Any(product => ReferenceEquals(product.GogGroup, row)))
                return;
            var groups = HasArchiveFilters || !row.Product.Registered ? _collapsedFilteredFamilies : _expandedFamilies;
            if (!groups.Add(row.Product.FamilyId))
                groups.Remove(row.Product.FamilyId);
            RebuildArchiveTable();
        });

        bool CanDownloadProduct(ArchiveTableRow? row) => download != null && row is { Product.Registered: true } && ArchiveRows.Contains(row) &&
            CanCheckArchive();
    }

    private async Task RunLocalArchiveCheckAsync(CancellationToken ct)
    {
        if (_libraryHealth == null || ConfirmedSelectionFor(Root) is not { } selection)
            return;
        var root = Root;
        try
        {
            var report = await _libraryHealth.CheckArchiveAsync(selection, ct);
            if (!_disposed && root == Root && !IsTargetLocked)
                await ReadOverviewAsync(selection, root, ct, observed: report.Overview);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (!_disposed)
                RefreshLocalArchiveCheck();
        }
    }

    internal void SetKnownArchiveUpdates(GogArchiveOfferSnapshot? snapshot)
    {
        _knownUpdates = snapshot;
        RebuildOverview();
        if (_overview is { } overview && ConfirmedSelectionFor(Root) is { } settings)
            _ = ReloadStoredChecksAsync(settings, overview, CancellationToken.None);
    }

    internal async Task ApplyUpdateSearchAsync(DownloadSettings settings, GogArchiveOverview overview, GogArchiveOfferSnapshot? offers,
        (GogArchiveLocalCheck? Latest, GogArchiveLocalCheck? Successful) checks, CancellationToken ct)
    {
        if (LoadAssignments.IsRunning && LoadAssignments.ExecutionTask is { } loading)
            await loading.WaitAsync(ct);
        if (_disposed || settings != ConfirmedSelectionFor(Root) || ct.IsCancellationRequested)
            return;

        SetLocalArchiveCheck(checks.Latest, successful: checks.Successful);
        _knownUpdates = offers;
        if (!IsTargetLocked && IsArchiveHome)
            await ReadOverviewAsync(settings, Root, ct, observed: overview, onlyIfIdle: true);
        else if (_overview is { } current)
            await ReloadStoredChecksAsync(settings, current, ct);
    }

    private void RefreshArchiveNavigation()
    {
        OnPropertyChanged(nameof(IsArchiveHome));
        RefreshArchiveCleanupPolicy();
        OnPropertyChanged(nameof(ShowInitialArchiveLoading));
        OnPropertyChanged(nameof(IsImportPage));
        OnPropertyChanged(nameof(IsRecoveryPage));
        OnPropertyChanged(nameof(IsIgnoredPage));
        if (!IsIgnoredPage) LeaveIgnoredInventory();
        RefreshIgnoredCommands();
        RefreshCleanupCommands();
        CheckIntegrity.NotifyCanExecuteChanged();
        CheckInstallerIntegrity.NotifyCanExecuteChanged();
    }

    private void RefreshArchiveHeader()
    {
        OnPropertyChanged(nameof(ShowInitialArchiveLoading));
        OnPropertyChanged(nameof(ShowArchiveStatus));
        OnPropertyChanged(nameof(ShowArchiveTable));
        OnPropertyChanged(nameof(SharedArchivePath));
        OnPropertyChanged(nameof(GogArchiveConnection));
        OnPropertyChanged(nameof(GogArchiveConnectionDetails));
        OnPropertyChanged(nameof(ArchiveStatusTitle));
        OnPropertyChanged(nameof(CanReloadUnavailableArchive));
        OnPropertyChanged(nameof(RegisteredArchiveProducts));
        OnPropertyChanged(nameof(KnownArchiveUpdates));
        OnPropertyChanged(nameof(AffectedArchiveProducts));
        OnPropertyChanged(nameof(UnassignedInstallerCount));
        OnPropertyChanged(nameof(ArchiveProblemCount));
        OnPropertyChanged(nameof(MatchingArchiveProducts));
        OnPropertyChanged(nameof(ArchiveTotals));
        OnPropertyChanged(nameof(ArchiveSummary));
        OnPropertyChanged(nameof(ArchivePathForDisplay));
        OnPropertyChanged(nameof(LocalCheckNotice));
        OnPropertyChanged(nameof(LocalTotals));
        OnPropertyChanged(nameof(ArchiveFilterTotal));
        OnPropertyChanged(nameof(ShowArchiveFilterTotal));
        OnPropertyChanged(nameof(ArchiveCleanupPolicy));
        OnPropertyChanged(nameof(ArchiveSetupError));
        OnPropertyChanged(nameof(ArchiveSetupNotice));
        RefreshIntegrityPresentation();
        DownloadInstaller?.NotifyCanExecuteChanged();
        RefreshArchiveUpdateCommands();
        RefreshItchCommands();
    }

    private Dictionary<OverviewProductRow, GameArchiveLocalState> _localPresentation = [];

    private IEnumerable<GogArchiveLocalFinding> FindingsFor(OverviewProductRow row) => _localByProduct[row.Id];

    private GameArchiveLocalState LocalState(OverviewProductRow row)
    {
        if (!_localPresentation.TryGetValue(row, out var state))
        {
            state = EvaluateLocalState(row, FindingsFor(row), _storedChecks);
            _localPresentation.Add(row, state);
        }
        return state;
    }

    private static GameArchiveLocalState EvaluateLocalState(OverviewProductRow row, IEnumerable<GogArchiveLocalFinding> findings, StoredChecks checks)
    {
        if (row.HasProblems || row.HasVerificationFindings ||
            findings.Any(finding => finding.Kind is not (GogArchiveLocalFindingKind.MissingInstaller or GogArchiveLocalFindingKind.MissingDirectory)) ||
            row.InstallerSets.Any(set => set.HasChangedMetadata || set.Receipt is { } receipt &&
                checks.Content.TryGetValue((receipt.Assignment.ProductId, receipt.GenerationId), out var check) &&
                !check.Stale && check.Observation.Parts.Any(part => part.Finding == GogArchiveIntegrityFinding.Damaged)) ||
            row.Presence.Any(set => (set.File != null || set.Receipt != null) &&
                set.State is GogArchivePresenceState.Unassessable or GogArchivePresenceState.Unknown))
            return GameArchiveLocalState.Problem;
        if (findings.Any() || row.Presence.Any(set => set.State is GogArchivePresenceState.Incomplete or GogArchivePresenceState.Missing &&
            (set.File != null || set.Receipt != null)))
            return GameArchiveLocalState.Incomplete;
        return row.Presence.Count != 0 && row.Presence.All(set => set.State == GogArchivePresenceState.Complete)
            ? GameArchiveLocalState.Ok : GameArchiveLocalState.Unchecked;
    }

    private string DescribeLocalState(OverviewProductRow row) => LocalStatusText(LocalState(row));

    internal static string LocalStatusText(GameArchiveLocalState state) => state switch
    {
        GameArchiveLocalState.Ok => Label("LocalOk", "OK"),
        GameArchiveLocalState.Incomplete => Label("Incomplete", "Incomplete"),
        GameArchiveLocalState.Problem => Label("Problem", "Problem"),
        GameArchiveLocalState.Unavailable => GameArchiveStrings.Get("LocalUnavailable", "Unavailable"),
        _ => Label("Unchecked", "Unchecked")
    };

    private string ProofStatus(OverviewProductRow row)
    {
        var proven = row.InstallerSets.Any(set => set.Receipt is { IsFullyRemoved: false });
        var pending = row.InstallerSets.Any(set => set.Receipt == null && !set.HasCompletedRemoval) ||
            FindingsFor(row).Any(finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate);
        return !row.Registered ? StatusName(GogArchiveUpdateStatus.NotRegistered) : !proven
            ? GogArchiveStrings.Get("Manager.NoReceipt", "Assigned · No active package receipt")
            : pending ? GogArchiveStrings.Get("Manager.SomeReceipts", "Assigned · Some sets have package receipts")
            : GogArchiveStrings.Get("Manager.HasReceipt", "Assigned · Package receipt available");
    }

    private sealed record LocalFindingsProjection(ILookup<string?, GogArchiveLocalFinding> ByProduct,
        ArchiveFindingRow[] Unassigned, ArchiveFindingRow[] Problems);

    private static LocalFindingsProjection BuildLocalFindings(GogArchiveOverview? overview, GogArchivePresence presence, GogArchiveLocalCheck? local,
        IReadOnlyDictionary<string, string> owners, IReadOnlyList<GogArchiveReceiptIssue> issues)
    {
        var current = (overview?.Manifest.Assignments ?? []).SelectMany(assignment =>
            presence[assignment.ProductId].SelectMany(set =>
                (set.MissingParts ?? []).Select(name => new GogArchiveLocalFinding(GogArchiveLocalFindingKind.MissingInstaller,
                    set.Directory == "." ? name : Path.Combine(set.Directory, name), assignment))
                .Concat(set.ReceiptProtection.Where(issue => issue.Kind == GogArchivePresenceIssueKind.ChangedFile && issue.File != null)
                    .Select(issue => new GogArchiveLocalFinding(GogArchiveLocalFindingKind.ChangedInstaller,
                        set.Directory == "." ? issue.File! : Path.Combine(set.Directory, issue.File!), assignment)))));
        var findings = (local?.Findings ?? []).Concat(current)
            .DistinctBy(finding => (finding.Kind, finding.Path, finding.Assignment?.ProductId)).ToArray();
        var byOwner = findings.ToLookup(finding => finding.Assignment?.ProductId ??
            (finding.Kind == GogArchiveLocalFindingKind.Unreadable ? owners.GetValueOrDefault(finding.Path) : null),
            StringComparer.Ordinal);
        var unowned = byOwner[null];
        var unassigned = unowned.Where(finding =>
            finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate).Select(DescribeFinding).ToArray();
        var installerFolders = unassigned.Select(row => RelativeParent(row.Path)).ToHashSet(StringComparer.Ordinal);
        var general = unowned.Where(finding => finding.Kind != GogArchiveLocalFindingKind.InstallerCandidate &&
            // An unassigned directory describes the same open sets already shown with their paths.
            (finding.Kind != GogArchiveLocalFindingKind.UnassignedDirectory || !installerFolders.Contains(finding.Path))).ToArray();
        var localPaths = findings.Select(finding => finding.Path).ToHashSet(StringComparer.Ordinal);
        var problems = general.Select(DescribeFinding).Concat(issues.Where(issue => !localPaths.Contains(issue.RelativePath))
            .DistinctBy(issue => issue.RelativePath).Select(issue =>
                new ArchiveFindingRow(DescribeIssue(issue), issue.RelativePath, FolderAdvice))).ToArray();
        return new(byOwner, unassigned, problems);
    }

    private static string RelativeParent(string path) => Path.GetDirectoryName(path) is { Length: > 0 } dir ? dir : ".";
    private static GogArchiveInstallerReference ReferenceForFinding(GogArchiveLocalFinding finding) =>
        new(RelativeParent(finding.Path), Path.GetFileName(finding.Path));

    private OverviewGenerationRow? ReceiptForFinding() =>
        SelectedProductFinding?.Finding is { Kind: GogArchiveLocalFindingKind.ChangedInstaller or
            GogArchiveLocalFindingKind.MissingInstaller or GogArchiveLocalFindingKind.Unreadable } finding &&
            SelectedOverviewProduct is { } product
            ? product.InstallerSets.FirstOrDefault(row => row.Receipt is { } receipt &&
                receipt.SourceDirectory == RelativeParent(finding.Path) &&
                receipt.ActiveParts().Any(part => part.RelativePath == Path.GetFileName(finding.Path)))
            : null;

    private static string FolderAdvice => GogArchiveStrings.Get("Manager.FindingFolder",
        "Check the archive drive, the path and its access permissions, then run the local check again.");

    private static ArchiveFindingRow DescribeFinding(GogArchiveLocalFinding finding) =>
        new(GogArchiveStrings.LocalFinding(finding), finding.Path, finding.Kind switch
        {
            GogArchiveLocalFindingKind.InstallerCandidate when finding.Assignment == null || finding.NeedsAssignment =>
                GogArchiveStrings.Get("Manager.FindingImport", "Review the selected file or set in the import assistant."),
            GogArchiveLocalFindingKind.InstallerCandidate when finding.Installer?.HasNumberingGap == true =>
                GogArchiveStrings.Get("Manager.FindingParts", "Check the set for missing or ambiguous numbered parts."),
            GogArchiveLocalFindingKind.InstallerCandidate =>
                GogArchiveStrings.Get("Manager.FindingVerify", "Verify this installer set to establish its package evidence."),
            GogArchiveLocalFindingKind.ChangedInstaller =>
                GogArchiveStrings.Get("Manager.FindingIntegrity", "Run an integrity check for the affected package receipt."),
            GogArchiveLocalFindingKind.MissingInstaller =>
                GogArchiveStrings.Get("Manager.FindingMissing", "Inspect the path or run a package integrity check if a receipt is available."),
            _ => FolderAdvice
        }) { Finding = finding };

    private void RefreshFindingActions()
    {
        OnPropertyChanged(nameof(SelectedNeedsImport));
        OnPropertyChanged(nameof(SelectedCanVerify));
        OnPropertyChanged(nameof(SelectedCanInvestigate));
        OnPropertyChanged(nameof(ShowFindingInvestigation));
        VerifySelectedInstaller?.NotifyCanExecuteChanged();
        InvestigateInstaller?.NotifyCanExecuteChanged();
        RefreshIgnoredCommands();
    }

    private void RefreshLocalProduct()
    {
        var previous = SelectedProductFinding?.Path;
        _selectedLocalFindings = SelectedOverviewProduct is { } product ? FindingsFor(product)
            .Where(finding => finding.Kind != GogArchiveLocalFindingKind.PublicationPending).Select(DescribeFinding).ToArray() : [];
        OnPropertyChanged(nameof(SelectedLocalStatus));
        OnPropertyChanged(nameof(SelectedProof));
        OnPropertyChanged(nameof(SelectedArchiveSize));
        OnPropertyChanged(nameof(SelectedProductGog));
        OnPropertyChanged(nameof(SelectedProductOfferChecks));
        OnPropertyChanged(nameof(SelectedProductLocal));
        OnPropertyChanged(nameof(SelectedActionNotice));
        OnPropertyChanged(nameof(SelectedProductPath));
        OnPropertyChanged(nameof(SelectedInstallerHasOwnFolder));
        OnPropertyChanged(nameof(SelectedLocalFindings));
        OnPropertyChanged(nameof(HasSelectedLocalFindings));
        SelectedProductFinding = _selectedLocalFindings.FirstOrDefault(row => row.Path == previous) ?? _selectedLocalFindings.FirstOrDefault();
        OnPropertyChanged(nameof(UnassignedArchiveFindings));
        OnPropertyChanged(nameof(ArchiveProblems));
        OnPropertyChanged(nameof(HasUnassignedArchiveFindings));
        OnPropertyChanged(nameof(HasUnassignedInstallers));
        OnPropertyChanged(nameof(HasArchiveProblems));
        RefreshFindingActions();
    }

    private bool HasArchiveFilters => !string.IsNullOrWhiteSpace(TitleSearch) || StatusFilter?.Key != null ||
        LocalStatusFilter?.Key != null || PlatformFilter?.Key != null || LanguageFilter?.Key != null || CleanupFilter?.Key != null;

    private void RebuildArchiveTable(bool archiveChanged = false)
    {
        var selection = SelectedArchiveRow?.Product.Id;
        var priorIndex = IndexOfRow(ArchiveRows, SelectedArchiveRow);
        var rows = IncludesSource(GameArchiveSource.Gog) ? GroupArchiveProducts(_archiveFamilies, OverviewProducts) : [];
        _updatingArchiveRows = true;
        try { if (!ArchiveRows.SequenceEqual(rows)) ArchiveRows = rows; }
        finally { _updatingArchiveRows = false; }
        // GOG-only callers also select through ArchiveRows. The common list
        // owns selection whenever another provider is present.
        var gogSelection = _itchArchiveStore == null && SelectedGameArchiveRow?.Key.Source != GameArchiveSource.Local
            ? rows.FirstOrDefault(row => row.Product.Id == selection) ?? NearestArchiveMatch(rows, priorIndex, row => !row.IsContext)
            : null;
        RebuildGameArchiveRows(gogSelection == null ? null : new(GameArchiveSource.Gog, gogSelection.Product.Id));
        UpdateInstallerSets(SelectedOverviewGeneration?.Key);
        RefreshOriginalApprovalCommands();
        if (archiveChanged) RefreshArchiveHeader();
        else
        {
            OnPropertyChanged(nameof(MatchingArchiveProducts));
            OnPropertyChanged(nameof(ShowArchiveFilterTotal));
            RefreshArchiveUpdateCommands();
        }
    }

    private IReadOnlyList<ArchiveTableRow> GroupArchiveProducts(ILookup<string, OverviewProductRow> families,
        IReadOnlyList<OverviewProductRow> matching, bool historical = false)
    {
        var rows = new List<ArchiveTableRow>();
        var discoveryFilter = HasArchiveFilters;
        HashSet<string>? found = null;
        HashSet<string>? visited = null;
        foreach (var product in matching)
        {
            if (!product.Registered) continue;
            var familyId = product.FamilyId;
            var family = families[familyId];
            if (familyId == product.Id && family.Count() == 1)
            {
                rows.Add(BuildRow(product, false, false, false, false));
                continue;
            }
            visited ??= new(StringComparer.Ordinal);
            if (!visited.Add(familyId)) continue;
            found ??= matching.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var registered = family.Where(row => row.Registered);
            var parent = registered.FirstOrDefault(row => row.Id == familyId);
            // The inventory is already ordered by family and title. Only the
            // members of a matching family need their title order restored.
            var children = registered.Where(row => row.Id != familyId && found.Contains(row.Id))
                .OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            var expanded = StatusFilter?.Key == "UpdateAvailable" ||
                (discoveryFilter || parent?.Registered == false ? !_collapsedFilteredFamilies.Contains(familyId) : _expandedFamilies.Contains(familyId));
            if (parent == null && children.Length != 0 && discoveryFilter)
                parent = new OverviewProductRow(familyId, children[0].Family, null, children[0].Family,
                    familyId, [], [], [], [], []);
            if (parent != null)
            {
                var context = !found.Contains(parent.Id);
                var row = BuildRow(parent, children.Length > 0, expanded, false, context);
                if (context)
                    row.SetContextChildren(children.Length);
                if (!context && !expanded && !historical && children.Length != 0 &&
                    !parent.Variants.Any(variant => variant.Status == GogArchiveUpdateStatus.UpdateAvailable))
                {
                    if (children.Any(child => child.Variants.Any(variant => variant.Status == GogArchiveUpdateStatus.UpdateAvailable)))
                        row.SetDlcUpdate(children);
                    else if (registered.Any(member => member.Variants.Any(variant => variant.Status != GogArchiveUpdateStatus.Current)))
                        row.SetFamilyUnchecked(children);
                }
                rows.Add(row);
            }
            if (parent == null || expanded)
                rows.AddRange(children.Select(child => BuildRow(child, false, false, parent != null, false)));
        }
        return rows;

        ArchiveTableRow BuildRow(OverviewProductRow product, bool children, bool expanded, bool child, bool context)
        {
            var variants = context ? product.Variants : historical
                ? product.Variants.Where(MatchesPlatformAndLanguage).ToArray() : VisibleOfferVariants(product);
            var state = historical ? UnavailableGogState : product.Registered ? LocalState(product) : GameArchiveLocalState.Unchecked;
            // Family summaries depend on the complete matching child set.
            // Simple rows can be reused for identical presentation inputs.
            if (!historical && !children && !context && product.TableRow is { } cached &&
                cached.IsChild == child && cached.State == state && ReferenceEquals(cached.DisplayVariants, variants))
                return cached;
            var row = new ArchiveTableRow(product, ArchiveColumns, children, expanded, child, context, variants, state);
            if (!historical && !children && !context) product.TableRow = row;
            return row;
        }
    }

    private static int IndexOfRow<T>(IReadOnlyList<T> rows, T? row) where T : class
    {
        if (row == null) return 0;
        if (rows is T[] array) return Array.IndexOf(array, row);
        for (var index = 0; index < rows.Count; index++)
            if (ReferenceEquals(rows[index], row)) return index;
        return -1;
    }

    private static T? NearestArchiveMatch<T>(IReadOnlyList<T> rows, int index, Func<T, bool> matches) where T : class
    {
        if (rows.Count == 0) return null;
        index = Math.Clamp(index, 0, rows.Count - 1);
        for (var distance = 0; distance < rows.Count; distance++)
        {
            if (index + distance < rows.Count && matches(rows[index + distance])) return rows[index + distance];
            if (distance != 0 && index - distance >= 0 && matches(rows[index - distance])) return rows[index - distance];
        }
        return rows[index];
    }

    public sealed record ArchiveFindingRow(string Status, string Path, string Advice)
    {
        internal GogArchiveLocalFinding? Finding { get; init; }
        public string FileName => System.IO.Path.GetFileName(Path);
        public string Label => Status + " · " + FileName;
        public string Files => Finding?.Installer?.Parts is { } parts ? string.Join(Environment.NewLine, parts) : Path;
        public string Details => string.Join(Environment.NewLine, Status, Files, Advice);
    }

    public sealed class ArchiveTableRow
    {
        internal ArchiveTableRow(OverviewProductRow product, ImportColumnLayout columns, bool hasChildren, bool expanded, bool child,
            bool context, IReadOnlyList<OverviewVariantRow> variants, GameArchiveLocalState localState)
        {
            Product = product;
            Columns = columns;
            HasChildren = hasChildren;
            IsContext = context;
            IsChild = child;
            State = localState;
            Indicator = expanded ? "▾" : "▸";
            Title = child ? "    " + product.Title : product.Title;
            DisplayVariants = variants;
            var display = product.Registered ? product.ColumnsFor(variants) : null;
            Platform = display?.Platform ?? string.Empty;
            PlatformDetails = display?.Platforms ?? string.Empty;
            Version = display?.Version ?? string.Empty;
            VersionDetails = display?.VersionDetails ?? string.Empty;
            ShortOfferStatus = display?.Display.Text ?? string.Empty;
            OfferAttention = display?.Display.Attention == true;
            LocalAttention = product.Registered && localState is GameArchiveLocalState.Problem or GameArchiveLocalState.Incomplete or GameArchiveLocalState.Unavailable;
            OfferStatus = display?.OfferStatus ?? GogArchiveStrings.Get("Manager.GroupContext", "Product group");
            LocalStatus = product.Registered ? LocalStatusText(localState) : string.Empty;
            StatusDetails = display == null ? OfferStatus : LocalStatus + Environment.NewLine + display.Details;
        }

        internal void SetContextChildren(int count)
        {
            ContextNotice = count == 1 ? GogArchiveStrings.Get("Manager.ContextChild", "One expansion matches the current filters.") :
                Format("Manager.ContextChildren", "{0:N0} expansions match the current filters.", count);
            if (!Product.Registered)
                ContextNotice = GogArchiveStrings.Get("Manager.ContextMissingBase", "The main game is not archived.") + " " + ContextNotice;
        }

        internal void SetDlcUpdate(IEnumerable<OverviewProductRow> children)
        {
            ShortOfferStatus = GogArchiveStrings.Get("Updates.DlcAvailable", "DLC update available");
            OfferAttention = true;
            AppendChildDetails(children);
        }

        internal void SetFamilyUnchecked(IEnumerable<OverviewProductRow> children)
        {
            ShortOfferStatus = ShortOffer(GogArchiveUpdateStatus.Unchecked).Text;
            OfferAttention |= children.Any(child => child.Variants.Any(variant => variant.HasProviderError));
            AppendChildDetails(children);
        }

        private void AppendChildDetails(IEnumerable<OverviewProductRow> children) =>
            StatusDetails += Environment.NewLine + string.Join(Environment.NewLine, children.Select(child =>
                child.Title + " · " + string.Join(" · ", child.Variants.Select(variant => variant.Details))));

        public OverviewProductRow Product { get; }
        internal bool IsChild { get; }
        internal GameArchiveLocalState State { get; }
        private GameArchiveRow? _gameRow;
        internal GameArchiveRow GameRow(ImportColumnLayout columns, bool historical = false) =>
            _gameRow ??= new(new(GameArchiveSource.Gog, Product.Id), Title, Product.Family, Product.FamilyId,
                columns, this, historical: historical);
        internal IReadOnlyList<OverviewVariantRow> DisplayVariants { get; }
        public string ContextNotice { get; private set; } = "";
        public ImportColumnLayout Columns { get; }
        public string Title { get; }
        public string Platform { get; }
        public string PlatformDetails { get; }
        public string Version { get; }
        public string VersionDetails { get; }
        public string ShortOfferStatus { get; private set; }
        public bool OfferAttention { get; private set; }
        public bool LocalAttention { get; }
        public string OfferStatus { get; }
        public string LocalStatus { get; }
        public string StatusDetails { get; private set; }
        public bool IsContext { get; }
        public bool HasChildren { get; }
        public string Indicator { get; }
    }
}
