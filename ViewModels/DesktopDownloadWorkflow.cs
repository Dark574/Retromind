using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow(
    DesktopStoreWorkspace workspace,
    DesktopGogWorkflow gog,
    DesktopEpicWorkflow epic,
    DownloadManagerService manager,
    GogQueuedDownloadService gogDownloads,
    IErrorService errors,
    GogArchiveInventory? gogArchive = null,
    LibraryHealthService? libraryHealth = null,
    MetadataBackupService? metadataBackups = null,
    DesktopItchWorkflow? itch = null)
{
    private CancellationTokenSource? _checkCancellation;
    private Task _enqueueKnown = Task.CompletedTask;
    private Task _checks = Task.CompletedTask;
    private Task _stopTask = Task.CompletedTask;
    private readonly SemaphoreSlim _checkWake = new(0, 1);
    private bool _running;
    private AutomaticUpdateMode _automaticUpdateMode;
    private readonly GogArchiveManifestStore _cleanupArchive = new(checks: gogArchive?.CheckStore,
        installerDirectoryInUse: (archive, directory) => manager?.IsGogArchiveSourceInUse(archive, directory) == true,
        reserveCleanup: (key, completed, replacement, plan) => manager?.ReserveRemoval(key, completed, replacement, plan),
        archiveUse: key => manager?.GetArchiveUse(key) ?? Services.ArchiveRemoval.ArchiveUse.QueueUnavailable,
        finishRemoval: plan => manager?.FinishArchiveRemoval(plan) == true);
    private readonly LibraryHealthService _archiveHealth = libraryHealth ??
        new(AppPaths.DataRoot, AppPaths.LibraryRoot, gogArchive?.CheckStore);
    private event Action<GogArchiveCleanupRun>? CleanupChanged;

    internal void OnLibraryPublished(int version, ObservableCollection<MediaNode> roots)
    {
        var items = EnumerateItems(roots).ToArray();
        IndexGogOfferItems(items);
        IndexItchInstallations(items);
        var uniqueItems = items.GroupBy(item => item.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
        var installations = uniqueItems.Select(StoreInstallationReceipt.Read)
            .OfType<InstalledGameVersion>().ToDictionary(item => item.ItemId, StringComparer.Ordinal);
        var dlcs = uniqueItems.SelectMany(item => (item.GogDlcInstallations ?? []).GroupBy(dlc => dlc.ProductId, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => (item, dlc: group.Single()))).ToArray();
        manager.SetPublishedInstallations(installations.Values,
            dlcs.Select(pair => StoreInstallationReceipt.ReadDlc(pair.item, pair.dlc)).OfType<InstalledGameVersion>(),
            uniqueItems.Select(StoreInstallationReceipt.ReadLocalArchive).OfType<InstalledGameVersion>(),
            dlcs.Select(pair => StoreInstallationReceipt.ReadLocalArchiveDlc(pair.item, pair.dlc)).OfType<InstalledGameVersion>());
        workspace.StorePersistence.Confirm(version, items, workspace.FindParentNode, installations);
        if (_gameArchiveWindow?.DataContext is GogArchiveInventoryViewModel archive)
            Avalonia.Threading.Dispatcher.UIThread.Post(archive.RefreshLibraryGameLinks);
    }

    private static IEnumerable<MediaItem> EnumerateItems(IEnumerable<MediaNode> roots)
    {
        foreach (var node in roots)
        {
            foreach (var item in node.Items)
                yield return item;
            foreach (var item in EnumerateItems(node.Children))
                yield return item;
        }
    }

    internal void Start()
    {
        if (_running || !_stopTask.IsCompleted)
            return;
        _running = true;
        IndexGogOfferItems(AllItems());
        if (gogArchive != null)
        {
            gogArchive.OfferObserved += OnGogOfferObserved;
            gogArchive.OffersRecorded += OnArchiveOffersRecorded;
        }
        var settings = workspace.Settings.Downloads;
        _automaticUpdateMode = settings?.AutomaticUpdates ?? AutomaticUpdateMode.Disabled;
        gogDownloads.StagingReceiptReplacing = manager.PrepareGogStagingReceipt;
        gogDownloads.StagingArchiveConfirmed = manager.ConfirmPendingStagingArchive;
        manager.ItchArchiveRetired += OnItchArchiveChanged;
        manager.Start(settings, ExecuteAsync, AllItems().Where(IsExcluded).Select(item => item.Id),
            archiveHandoff: async (selection, completed, current, stagingReceiptReplacing) =>
            {
                var result = await _cleanupArchive.RunCompletionCleanupAsync(selection, completed, current,
                    stagingReceiptReplacing: stagingReceiptReplacing).ConfigureAwait(false);
                CleanupChanged?.Invoke(result.Status);
                if (result.Status == GogArchiveCleanupRun.PersistenceFailed)
                    errors.Report(new ErrorReport("Downloads.ArchiveCleanupFailed", ErrorSeverity.Warning,
                        nameof(DesktopDownloadWorkflow), "GOG archive cleanup could not safely record its progress."));
                return result;
            }, gogStagingTransfer: gogDownloads.WithInstallerTransferAsync,
            archiveRetirement: async (selection, products, current) =>
            {
                var result = await _cleanupArchive.FinishCompletedRemovalsAsync(selection, products, current).ConfigureAwait(false);
                CleanupChanged?.Invoke(result);
                if (result == GogArchiveCleanupRun.PersistenceFailed)
                    errors.Report(new ErrorReport("Downloads.ArchiveCleanupFailed", ErrorSeverity.Warning,
                        nameof(DesktopDownloadWorkflow), "GOG archive cleanup could not safely record its progress."));
            });
        gog.UpdateFound += EnqueueKnownUpdate;
        epic.UpdateFound += EnqueueKnownUpdate;
        gog.InstallationCompleted += manager.CompleteInstalledUpdate;
        epic.InstallationCompleted += manager.CompleteInstalledUpdate;
        gog.InstallationApplied += manager.RecordAppliedInstallation;
        gog.StageDirectStaging = manager.StageDirectGogStaging;
        gog.DirectArchiveManager = manager;
        gogDownloads.ArchivePublished += OnArchivePublishedForCleanup;
        manager.Changed += OnArchiveQueueChanged;
        CleanupChanged += OnArchiveCleanupForInstallOffer;
        OnArchiveQueueChanged();
        epic.InstallationApplied += manager.RecordAppliedInstallation;
        StartChecks();
        if (itch != null) itch.ArchiveChanged += OnItchArchiveChanged;
        if (itch?.UpdateProvider is { } provider) provider.AccountChanged += OnItchAccountChanged;
        IndexItchInstallations(AllItems());
        OnItchArchiveChanged(null);
    }

    private void OnArchivePublishedForCleanup(GogArchiveDestination _) => manager.RequestArchiveCleanup();

    private Task<GogArchiveCleanupRun> RunReviewedCleanupAsync(DownloadSettings selection, string? retry, CancellationToken ct) =>
        _cleanupArchive.RunCleanupAsync(selection, manager.Snapshot().Select(row => row.Job).ToArray(),
            () => manager.CanRunArchiveCleanup(selection), retry, ct);

    internal void SettingsChanged()
    {
        var settings = workspace.Settings.Downloads;
        if (_itchCheckTarget != null && _itchCheckTarget != ItchTarget(settings)) _itchArchiveUpdateCancellation?.Cancel();
        var previousMode = _automaticUpdateMode;
        _automaticUpdateMode = settings?.AutomaticUpdates ?? AutomaticUpdateMode.Disabled;
        _archiveInstallAttempts.Clear();
        manager.UpdateSettings(settings);
        gog.ApplyGogUpdateSettings(settings);
        if (settings?.GameArchiveDisabled == true && _gameArchiveWindow is { } archiveWindow)
            archiveWindow.Close();
        else if (_gameArchiveWindow?.DataContext is GogArchiveInventoryViewModel archive)
        {
            archive.RefreshConfiguredArchive();
            archive.RefreshConfiguredItchArchive();
            _ = archive.LoadLocalArchiveAsync();
        }
        if (_running)
        {
            OnItchArchiveChanged(null);
            TransferKnownUpdatesAndStartGogChecks(requestImmediateSweep: previousMode == AutomaticUpdateMode.Disabled);
            if (_checkWake.CurrentCount == 0)
                _checkWake.Release();
        }
    }

    private void StartChecks()
    {
        TransferKnownUpdatesAndStartGogChecks();
        _checkCancellation = new CancellationTokenSource();
        _checks = Task.WhenAll(CheckEpicUpdatesAsync(_checkCancellation.Token), CheckItchUpdatesInBackgroundAsync(_checkCancellation.Token));
    }

    private void TransferKnownUpdatesAndStartGogChecks(bool requestImmediateSweep = false)
    {
        if (!IsAutoEnabled)
            return;
        foreach (var item in AllItems())
        {
            if (item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreAvailableRevision, out var revision) &&
                !string.IsNullOrWhiteSpace(revision))
                EnqueueKnownUpdate(item, revision);
        }
        gog.StartGogUpdateBackgroundLoop(requestImmediateSweep);
    }

    internal event Action QueueChanged
    {
        add => manager.Changed += value;
        remove => manager.Changed -= value;
    }

    internal (DownloadState? Activity, bool NeedsRepair,
        IReadOnlySet<(string ItemId, string? StoreGameId)> PendingGogInstallations) GetQueueStatus() =>
        manager.GetQueueStatus();
    internal bool IsInstalling => manager.IsInstalling;
    internal bool HasOutstandingDownloads => manager.HasOutstandingWork;
    internal IDisposable? TryBeginLocalInstallation(string? itemId) => manager.TryBeginExclusiveInstallAccess(itemId);
    internal bool HasStoreActivity => IsInstalling || gog.HasForegroundOperation || epic.HasForegroundOperation;

    internal Task StopAsync() => _running ? _stopTask = StopCoreAsync() : _stopTask;

    private async Task StopCoreAsync()
    {
        _running = false;
        if (itch != null) itch.ArchiveChanged -= OnItchArchiveChanged;
        manager.ItchArchiveRetired -= OnItchArchiveChanged;
        if (itch?.UpdateProvider is { } provider) provider.AccountChanged -= OnItchAccountChanged;
        if (gogArchive != null)
        {
            gogArchive.OfferObserved -= OnGogOfferObserved;
            gogArchive.OffersRecorded -= OnArchiveOffersRecorded;
        }
        gog.UpdateFound -= EnqueueKnownUpdate;
        epic.UpdateFound -= EnqueueKnownUpdate;
        gog.InstallationCompleted -= manager.CompleteInstalledUpdate;
        epic.InstallationCompleted -= manager.CompleteInstalledUpdate;
        gog.InstallationApplied -= manager.RecordAppliedInstallation;
        gog.StageDirectStaging = null;
        gog.DirectArchiveManager = null;
        gogDownloads.ArchivePublished -= OnArchivePublishedForCleanup;
        manager.Changed -= OnArchiveQueueChanged;
        CleanupChanged -= OnArchiveCleanupForInstallOffer;
        epic.InstallationApplied -= manager.RecordAppliedInstallation;
        _archiveUpdateCancellation?.Cancel();
        _itchArchiveUpdateCancellation?.Cancel();
        var stopJobs = manager.StopAsync();
        var stopGog = gog.StopBackgroundChecksAsync();
        _checkCancellation?.Cancel();
        await Task.WhenAll(stopJobs, stopGog, _checks, _archiveUpdateTask, _itchArchiveUpdateTask, _offerUpdates, _archiveInstallOffers, _itchLocalRefresh);
        gogDownloads.StagingReceiptReplacing = null;
        gogDownloads.StagingArchiveConfirmed = null;
        _checkCancellation?.Dispose();
        _checkCancellation = null;
    }

    internal void Release() => manager.Release();

    private async Task CheckEpicUpdatesAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = TimeSpan.FromMinutes(5);
                try
                {
                    var eligible = await UiThreadHelper.InvokeAsync(() =>
                        IsAutoEnabled && !workspace.GetOperationInProgress() &&
                        AllItems().Any(item => EpicMediaItemStateHelper.CanCheckUpdates(item) && !IsExcluded(item)));
                    if (eligible && !await epic.HasUpdateSessionAsync(ct).ConfigureAwait(false))
                        delay = TimeSpan.FromMinutes(30);
                    else if (eligible)
                    {
                        var statuses = await epic.GetQueuedUpdateCatalogAsync(ct).ConfigureAwait(false);
                        var missing = await UiThreadHelper.InvokeAsync(() =>
                        {
                            var incomplete = false;
                            if (!IsAutoEnabled || ct.IsCancellationRequested)
                                return false;
                            if (workspace.GetOperationInProgress() || !epic.IsCurrentUpdateCatalog(statuses))
                                return true;
                            foreach (var item in AllItems())
                            {
                                if (IsExcluded(item) || !EpicMediaItemStateHelper.CanCheckUpdates(item) ||
                                    EpicMediaItemStateHelper.TryGetGameId(item) is not { } app)
                                    continue;
                                if (!statuses.TryGetValue(app, out var status))
                                {
                                    incomplete = true;
                                    continue;
                                }

                                if (epic.ApplyEpicUpdateCheckMetadata(item, status))
                                {
                                    workspace.MarkLibraryDirtyAndSaveSoon();
                                    workspace.RefreshActions();
                                }
                            }
                            return incomplete;
                        });
                        delay = missing ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(24);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    delay = TimeSpan.FromMinutes(15);
                    try
                    {
                        errors.Report(new ErrorReport("Downloads.EpicUpdateCheckFailed", ErrorSeverity.Warning,
                            nameof(DesktopDownloadWorkflow), "The Epic update catalog could not be checked.",
                            Context: new Dictionary<string, string> { ["ExceptionType"] = ex.GetType().Name }));
                    }
                    catch { /* Diagnostics cannot stop future checks. */ }
                }
                await _checkWake.WaitAsync(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private bool IsAutoEnabled => _running && _automaticUpdateMode != AutomaticUpdateMode.Disabled;

    private void EnqueueKnownUpdate(MediaItem item, string revision)
    {
        if (!IsAutoEnabled || IsExcluded(item))
            return;

        if (GogMediaItemStateHelper.HasUpdateAvailable(item) &&
            GogMediaItemStateHelper.IsRetromindManagedInstallation(item) &&
            GogMediaItemStateHelper.TryGetGameId(item) is { } gameId)
            _enqueueKnown = EnqueueAfterAsync(_enqueueKnown, DownloadStore.Gog, gameId);
        else if (EpicMediaItemStateHelper.HasUpdateAvailable(item) &&
                 EpicMediaItemStateHelper.TryGetGameId(item) is { } appName)
            _enqueueKnown = EnqueueAfterAsync(_enqueueKnown, DownloadStore.Epic, appName);

        async Task EnqueueAfterAsync(Task previous, DownloadStore store, string productId)
        {
            await previous;
            if (IsAutoEnabled && !IsExcluded(item))
                await manager.EnqueueAsync(item.Id, store, DownloadKind.Update, revision, automatic: true, storeGameId: productId);
        }
    }

    internal IReadOnlyCollection<string> GetPreparedDlcProducts(DownloadJob job)
    {
        if (job is not { Store: DownloadStore.Gog, Kind: DownloadKind.Update, StoreGameId: { } product,
            State: DownloadState.InstallationPending, PayloadReady: true }) return [];
        var item = FindUniqueItem(job.ItemId);
        return item != null && workspace.FindParentNode(item) != null && GogMediaItemStateHelper.TryGetGameId(item) == product
            ? DesktopGogWorkflow.ReadInstalledDlcs(item).Select(dlc => dlc.ProductId.Trim()).Distinct(StringComparer.Ordinal).ToArray() : [];
    }

    private Task<DownloadOutcome> ExecuteAsync(DownloadExecution execution, CancellationToken ct) =>
        UiThreadHelper.InvokeAsync(async () =>
        {
            var job = execution.Job;
            if (job.LocalArchive != null)
                return ExecuteOfflinePackage is { } offline
                    ? await offline(execution, ct)
                    : new DownloadOutcome(DownloadState.RepairRequired, DownloadReason.GameUnavailable, PayloadReady: true);
            if (job.GogPlan?.Local != null)
                return ExecuteLocalArchiveInstall is { } install
                    ? await install(execution, ct)
                    : new DownloadOutcome(DownloadState.RepairRequired, DownloadReason.GameUnavailable, PayloadReady: true);
            if (job.ArchiveDownload is { } archive)
            {
                var shared = manager.Snapshot().Select(row => row.Job)
                    .Where(other => other.KeepsPreparedGogSources && other.ArchiveTarget == archive.Target)
                    .SelectMany(other => other.GogPlan!.Components)
                    .FirstOrDefault(part => part is { Staging: not null, State: GogInstallComponentState.Ready } &&
                        part.Product == archive.Product.Id && part.Parent == archive.Product.BaseProductId &&
                        part.Platform == job.Platform && part.Revision == archive.ProviderRevision);
                return await gogDownloads.DownloadAsync(execution with { SharedArchiveStaging = shared },
                    archive.Product.Id, archive.Platform, null, null, ct, archive.Product.Title);
            }
            if (job.Itch?.Archive?.Only == true && itch != null)
                return await itch.ExecuteArchiveAsync(execution, ct);
            var item = FindUniqueItem(job.ItemId);
            if (item == null || workspace.FindParentNode(item) == null)
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.GameUnavailable);
            if (job.Store == DownloadStore.Itch)
                return itch != null ? await itch.ExecuteInstallAsync(item, execution, ct)
                    : new DownloadOutcome(DownloadState.Failed, DownloadReason.GameUnavailable);
            var gameId = job.Store == DownloadStore.Gog
                ? GogMediaItemStateHelper.TryGetGameId(item)
                : EpicMediaItemStateHelper.TryGetGameId(item);
            if (gameId == null || job.StoreGameId != null && job.StoreGameId != gameId)
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.GameUnavailable);
            if (job.Automatic && IsExcluded(item))
            {
                manager.SetAutomaticUpdateExcluded(item.Id, true);
                return new DownloadOutcome(DownloadState.Paused, DownloadReason.Excluded);
            }
            ct.ThrowIfCancellationRequested();
            return job.Store == DownloadStore.Gog
                ? await gog.RunQueuedDownloadAsync(gogDownloads, item, execution, ct)
                : await epic.RunQueuedUpdateAsync(item, execution, ct);
        }).Unwrap();

    private MediaItem? FindUniqueItem(string itemId)
    {
        MediaItem? match = null;
        foreach (var item in AllItems())
        {
            if (!string.Equals(item.Id, itemId, StringComparison.Ordinal))
                continue;
            if (match != null)
                return null;
            match = item;
        }
        return match;
    }

    private IEnumerable<MediaItem> AllItems()
    {
        var pending = new Stack<MediaNode>(workspace.GetRootItems());
        while (pending.TryPop(out var node))
        {
            foreach (var item in node.Items)
                yield return item;
            foreach (var child in node.Children)
                pending.Push(child);
        }
    }

    private static bool IsExcluded(MediaItem item) =>
        CustomFieldKeyHelper.IsExcludedFromAutomaticUpdates(item.CustomFields);
}
