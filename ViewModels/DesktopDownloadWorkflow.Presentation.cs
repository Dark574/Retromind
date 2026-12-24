using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow
{
    private Window? _downloadWindow;
    private Window? _gameArchiveWindow;
    internal Func<Task>? OpenArchiveSettings { get; set; }
    internal Func<Window, GogArchiveLocalInstaller, Task>? InstallArchivedGame { get; set; }
    internal Func<DownloadExecution, CancellationToken, Task<DownloadOutcome>>? ExecuteLocalArchiveInstall { get; set; }
    internal Func<Window, LocalArchiveStore, LocalArchivePackageKey, Task>? InstallOfflinePackage { get; set; }
    internal Func<Window, LocalArchiveStore, LocalArchivePackageKey, Task>? InstallOfflineAdditional { get; set; }
    internal bool IsLocalAdditionalReserved(string item) => manager.IsLocalAdditionalReserved(item);
    internal bool IsPlaying(string item) => manager.IsPlaying(item);
    internal bool CompleteLocalAdditional(Guid id, DownloadReason reason, int? exitCode = null) =>
        manager.CompleteLocalAdditional(id, reason, exitCode);
    internal Func<DownloadExecution, CancellationToken, Task<DownloadOutcome>>? ExecuteOfflinePackage { get; set; }

    internal bool EnqueueOfflinePackage(Guid id, string item, string platform, LocalArchiveInstallPlan plan) =>
        manager.EnqueueLocalArchive(id, item, platform, plan);

    internal bool CheckpointOfflinePackage(Guid id, LocalArchiveInstallPhase phase, string? directory = null,
        string? start = null, string? startIdentity = null, string? resultPrefix = null) =>
        manager.CheckpointLocalArchive(id, phase, directory, start, startIdentity, resultPrefix);

    internal GogPreparedInstallPlan[] CompletedManagedGogPlans() => manager.Snapshot().Select(row => row.Job)
        .Where(job => job is { State: DownloadState.Completed, GogPlan.Local: null })
        .Select(job => job.GogPlan).OfType<GogPreparedInstallPlan>().ToArray();

    internal bool EnqueueLocalArchiveInstallation(Guid job, string item, GogPreparedInstallPlan plan, GogArchiveTarget archive) =>
        manager.EnqueueLocalArchiveInstallation(job, item, plan, archive);

    internal GogArchiveManifestStore LocalArchiveSources => _cleanupArchive;

    internal void ShowDownloads(MediaItem? selected)
    {
        if (workspace.GetWindow() is not { } owner || !CanShowDownloadWindow(owner))
            return;
        if (_downloadWindow is { } existing)
        {
            existing.Activate();
            return;
        }
        var titles = AllItems().GroupBy(item => item.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Title, StringComparer.Ordinal);
        var dialog = new DownloadManagerView();
        var viewModel = new DownloadManagerViewModel(manager,
            id => titles.GetValueOrDefault(id) ?? AllItems().FirstOrDefault(item => item.Id == id)?.Title,
            selected, () => selected == null || workspace.FindParentNode(selected) == null ? null : StoreFor(selected),
            IsExcluded, SetExcluded, message => DesktopDialogs.ShowConfirmAsync(dialog, message),
            workspace.Settings.Downloads.GameArchiveDisabled ? null : ShowGameArchive, () => ShowUpdates(dialog), GetPreparedDlcProducts,
            () => selected != null && workspace.FindParentNode(selected) != null && ItchUpdateTarget.Capture(selected) != null,
            async job =>
            {
                var matching = AllItems().Where(item => item.Id == job.ItemId).Take(2).ToArray();
                await gog.RetryCompletedArchiveAsync(dialog, manager, job, matching is [var item] ? item : null);
                if (_gameArchiveWindow?.DataContext is GogArchiveInventoryViewModel archive)
                    archive.ArchiveMetadataChanged();
            }, confirmGogRecovery: message => DesktopDialogs.ShowConfirmAsync(dialog, message, preferCancel: true));
        dialog.DataContext = viewModel;
        _downloadWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            viewModel.Dispose();
            _downloadWindow = null;
        };
        dialog.Show(owner);
    }

    internal void ShowGameArchive()
    {
        if (workspace.GetWindow() is { } owner)
            ShowGameArchive(owner);
    }

    internal void ShowGameArchive(Window owner, bool showLocalCheck = false)
    {
        if (workspace.Settings.Downloads.GameArchiveDisabled || !CanShowDownloadWindow(owner))
            return;
        if (_gameArchiveWindow is { } existing)
        {
            if (showLocalCheck && existing.DataContext is GogArchiveInventoryViewModel archive)
                ApplyLocalCheck(archive, true);
            // A modal confirmation or editor belongs to the existing archive.
            // Bring it forward instead of interrupting the interaction underneath.
            var active = existing;
            while (active.OwnedWindows.LastOrDefault(window => window.IsDialog && window.IsVisible) is { } child)
                active = child;
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            if (active.WindowState == WindowState.Minimized)
                active.WindowState = WindowState.Normal;
            active.Activate();
            return;
        }
        if (gogArchive == null)
            return;
        var dialog = new GogArchiveInventoryView();
        GogArchiveInventoryViewModel? overview = null;
        var model = new GogArchiveInventoryViewModel(gogArchive, () => workspace.Settings.Downloads ?? new DownloadSettings(),
            () => dialog.ChooseFolderAsync(StoreInstallPathHelper.TryResolveStoredPath(workspace.Settings.Downloads.EffectiveGogArchiveDirectory, out var initial)
                ? initial : GogInstallerArchive.DefaultRoot), message => DesktopDialogs.ShowConfirmAsync(dialog, message),
            openGameArchiveSettings: OpenArchiveSettings,
            manifestStore: _cleanupArchive, runCleanup: RunReviewedCleanupAsync,
            downloadInstaller: async (productId, known) =>
            {
                var settings = workspace.Settings.Downloads;
                if (settings.GameArchiveRoot == null && !await Task.Run(() => GameArchiveConfiguration.HasLegacyArchive(settings, AppPaths.DataRoot)))
                {
                    if (OpenArchiveSettings != null) await OpenArchiveSettings();
                }
                else ShowInstallerPicker(dialog, productId, known);
            },
            openFolder: dialog.LaunchArchiveFolderAsync, backupService: metadataBackups,
            openBackupRestore: metadataBackups is { } service ? archiveId => ShowArchiveBackupDialogAsync(dialog, service, archiveId) : null,
            profileSettings: workspace.Settings, saveProfileSettings: workspace.SaveSettingsOnly, libraryHealth: _archiveHealth,
            removalQueue: manager,
            confirmDeletion: prompt => DesktopDialogs.ShowConfirmAsync(dialog, prompt.Message, prompt.Title,
                prompt.Files, preferCancel: true, constrainDetailsWidth: true, detailsHeading: prompt.Heading,
                confirmLabel: prompt.Confirm, cancelLabel: Resources.Strings.Button_Cancel, expandDetails: prompt.ExpandFiles),
            confirmRemoval: (message, files) => DesktopDialogs.ShowConfirmAsync(dialog, message, details: files,
                preferCancel: true, constrainDetailsWidth: true),
            installLocal: InstallArchivedGame is { } install ? source => install(dialog, source) : null,
            showInstallError: message => DesktopDialogs.ShowInfoAsync(dialog, message, showCopyButton: false),
            itchArchiveStore: itch == null ? null : new ItchArchiveStore(AppPaths.DataRoot),
            itchArchiveAction: itch == null ? null : async (action, entry) =>
            {
                if (workspace.Settings.Downloads.ItchArchiveIdentity == null && action is DesktopItchWorkflow.ArchiveAction.Import or DesktopItchWorkflow.ArchiveAction.Download)
                {
                    if (OpenArchiveSettings != null) await OpenArchiveSettings();
                    return;
                }
                await itch.RunArchiveActionAsync(dialog, action, entry);
            },
            importLocalArchive: async () =>
            {
                var settings = workspace.Settings.Downloads;
                if (settings.GameArchiveRoot == null && !await Task.Run(() => GameArchiveConfiguration.HasLegacyArchive(settings, AppPaths.DataRoot)))
                {
                    if (OpenArchiveSettings != null) await OpenArchiveSettings();
                    return;
                }
                await OpenLocalImportAsync([]);
            });
        overview = model;
        model.SearchUnrecordedFiles = new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(async () =>
        {
            using var search = new ArchiveFileSearchViewModel(new ArchiveFileSearch(AppPaths.DataRoot, _cleanupArchive),
                () => workspace.Settings.Downloads, dialog.LaunchArchiveFolderAsync);
            var results = new ArchiveFileSearchView { DataContext = search };
            results.Opened += (_, _) => search.Search.Execute(null);
            await results.ShowDialog(dialog);
        });
        model.ConfirmFamilyRemoval = async (main, overview, choices) =>
        {
            var prompt = GogArchiveInventoryViewModel.DescribeRemoval(main, overview);
            var confirmation = new ConfirmView { Title = prompt.Title, DataContext = prompt.Message };
            confirmation.SetButtonLabels(prompt.Confirm, Resources.Strings.Button_Cancel);
            confirmation.PreferCancel();
            var selected = confirmation.ShowFamilyRemoval(main, overview, choices);
            return await confirmation.ShowDialog<bool>(dialog) ? selected() : null;
        };
        model.ConfigureLocalTransfer(OpenLocalImportAsync);
        async Task OpenLocalImportAsync(string[] paths)
        {
            var imported = await new LocalArchiveImportView().OpenAsync(dialog, CreateLocalArchiveStore(), dialog.LaunchArchiveFolderAsync,
                gameChoices: overview!.GameLinkChoices, prefill: paths.Length == 0 ? null : paths,
                suggestGame: overview!.SuggestLocalGameLink);
            if (!imported.Imported) return;
            await overview!.RefreshImportedLocalPackagesAsync(imported.ImportedResults);
            await overview!.RefreshTransferredGogPathsAsync(imported.ImportedResults.SelectMany(result => result.MovedGogPaths ?? [])
                .ToHashSet(StringComparer.Ordinal));
        }

        model.ConfigureGameLinks(() => LocalArchiveGameChoices.Library(workspace.GetRootItems(), workspace.Settings));
        model.ConfigureLocalArchive(CreateLocalArchiveStore, async (catalog, edit) =>
            (await new LocalArchiveImportView().OpenAsync(dialog, CreateLocalArchiveStore(), dialog.LaunchArchiveFolderAsync,
                edit with { LibraryReference = HasLocalArchiveLibraryReference, ReserveAssignment = manager.ReserveLocalArchiveAssignment },
                catalog, manager.IsLocalArchivePackageInUse, model.GameLinkChoices)).SavedEdit,
            InstallOfflinePackage is { } offline ? (store, key) => offline(dialog, store, key) : null,
            message => DesktopDialogs.ShowInfoAsync(dialog, message, showCopyButton: false),
            InstallOfflineAdditional is { } additional ? (store, key) => additional(dialog, store, key) : null);
        bool HasLocalArchiveLibraryReference(LocalArchivePackageKey key)
        {
            var product = LocalArchiveInstallPlan.ProductKey(key.Product);
            var package = key.Package.ToString("N");
            return UiThreadHelper.InvokeAsync(() => HasReference(workspace.GetRootItems())).GetAwaiter().GetResult();

            bool HasReference(IEnumerable<MediaNode> nodes) => nodes.Any(node =>
                node.Items.Any(item =>
                    item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct) == product &&
                    (item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchivePackage) is not { Length: > 0 } id || id == package)) ||
                HasReference(node.Children));
        }
        ApplyLocalCheck(model, showLocalCheck);
        model.ConfigureArchiveUpdates(StartArchiveUpdates, () => _archiveUpdateCancellation?.Cancel());
        model.ItchArchiveChanged = OnItchArchiveChanged;
        model.ItchVersionChanged = (prior, entry) => _ = RefreshItchVersionsAsync(entry, prior: prior);
        model.ConfigureItchUpdates(itch?.UpdateProvider, StartItchArchiveUpdates, () => _itchArchiveUpdateCancellation?.Cancel(), StartItchArchiveUpdates, StartDetectedItchUpdate);
        model.SetArchiveUpdateProgress(_archiveUpdateCancellation != null || _itchArchiveUpdateCancellation != null,
            _archiveUpdateCancellation != null || _itchArchiveUpdateText.Length == 0 ? _archiveUpdateText : _itchArchiveUpdateText,
            itch: _itchArchiveUpdateCancellation != null);
        void RefreshLocalCheck() => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gameArchiveWindow, dialog))
                ApplyLocalCheck(model, false);
        });
        _archiveHealth.ArchiveChecked += RefreshLocalCheck;
        dialog.DataContext = model;
        StartOnFirstOpen(dialog, () =>
        {
            model.LoadAssignments.Execute(null);
            _ = model.RefreshItchArchiveAsync();
            _ = model.LoadLocalArchiveAsync();
        });
        void RefreshItch(string? gameId) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gameArchiveWindow, dialog))
                _ = model.RefreshItchArchiveAsync(gameId);
        });
        if (itch != null) itch.ArchiveChanged += RefreshItch;
        manager.ItchArchiveRetired += RefreshItch;
        void ItchAccountChanged() => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gameArchiveWindow, dialog))
                model.InvalidateItchAccount();
        });
        if (itch?.UpdateProvider is { } itchProvider) itchProvider.AccountChanged += ItchAccountChanged;
        void RefreshPublished(GogArchiveDestination destination) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gameArchiveWindow, dialog))
                model.ArchivePublished(destination);
        });
        gogDownloads.ArchivePublished += RefreshPublished;
        void RefreshCleanup(GogArchiveCleanupRun result) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gameArchiveWindow, dialog))
                model.RefreshCleanupResults(result);
        });
        CleanupChanged += RefreshCleanup;
        var closingAfterImport = false;
        var waitingForImport = false;
        dialog.Closing += async (_, closing) =>
        {
            if (closingAfterImport) return;
            if (waitingForImport || dialog.IsVisible && (model.CanCancelApprovals || model.RemoveReviewedInstaller.IsRunning || model.InstallSelectedArchive.IsRunning ||
                model.InstallLocalPackage?.IsRunning == true || model.InstallLocalAdditional?.IsRunning == true || model.EditLocalPackage?.IsRunning == true))
            {
                closing.Cancel = true;
                return;
            }
            var pending = model.CancelImportWorkForClose(includeApprovals: !dialog.IsVisible);
            if (pending.Length == 0) return;
            closing.Cancel = true;
            waitingForImport = true;
            try
            {
                await Task.WhenAll(pending);
                closingAfterImport = true;
                Dispatcher.UIThread.Post(dialog.Close);
            }
            finally { waitingForImport = false; }
        };
        _gameArchiveWindow = dialog;
        dialog.Closed += (_, _) => ReleaseArchiveWindow();
        try { dialog.Show(owner); }
        catch
        {
            ReleaseArchiveWindow();
            throw;
        }

        void ReleaseArchiveWindow()
        {
            if (!ReferenceEquals(_gameArchiveWindow, dialog))
                return;
            _gameArchiveWindow = null;
            if (itch != null) itch.ArchiveChanged -= RefreshItch;
            manager.ItchArchiveRetired -= RefreshItch;
            if (itch?.UpdateProvider is { } accountProvider) accountProvider.AccountChanged -= ItchAccountChanged;
            gogDownloads.ArchivePublished -= RefreshPublished;
            _archiveHealth.ArchiveChecked -= RefreshLocalCheck;
            CleanupChanged -= RefreshCleanup;
            model.Dispose();
        }

        void ApplyLocalCheck(GogArchiveInventoryViewModel archive, bool show)
        {
            var checks = _archiveHealth.ArchiveChecks;
            archive.SetLocalArchiveCheck(checks.Latest, show, checks.Successful);
        }
    }

    internal LocalArchiveStore CreateLocalArchiveStore()
    {
        return new LocalArchiveStore(AppPaths.DataRoot, protectedRoots: OtherArchiveRoots(), sharedSettings: workspace.Settings.Downloads,
            transferQueue: manager, transferGog: _cleanupArchive);
    }

    internal string[] OtherArchiveRoots()
    {
        var settings = workspace.Settings.Downloads ?? new DownloadSettings();
        var roots = new List<string> { GogInstallerArchive.DefaultRoot };
        foreach (var configured in new[] { settings.EffectiveGogArchiveDirectory, settings.EffectiveItchArchiveDirectory })
            if (StoreInstallPathHelper.TryResolveStoredPath(configured, out var path))
                roots.Add(path);
        return roots.ToArray();
    }

    private static bool CanShowDownloadWindow(Window owner) =>
        owner.IsVisible && owner.DataContext is not MainWindowViewModel { FullScreenContent: not null };

    private static void StartOnFirstOpen(Window window, Action start)
    {
        window.Opened += Opened;

        void Opened(object? sender, EventArgs args)
        {
            window.Opened -= Opened;
            start();
        }
    }

    private Task ShowArchiveBackupDialogAsync(Window owner, MetadataBackupService backupService, string archiveId)
    {
        var viewModel = new MetadataBackupViewModel(backupService, null, null, false,
            () => workspace.Settings.Downloads, archiveOnlyId: archiveId);
        return new MetadataBackupView { DataContext = viewModel }.ShowDialog(owner);
    }

    private static DownloadStore? StoreFor(MediaItem? item)
    {
        if (GogMediaItemStateHelper.TryGetGameId(item) != null)
            return DownloadStore.Gog;
        if (EpicMediaItemStateHelper.CanCheckUpdates(item))
            return DownloadStore.Epic;
        return null;
    }

    internal void SetExcluded(MediaItem item, bool excluded)
    {
        if (workspace.FindParentNode(item) == null)
            return;

        if (ItchUpdateTarget.Capture(item) != null)
        {
            var fields = new Dictionary<string, string>(item.CustomFields, item.CustomFields.Comparer);
            if (excluded)
                fields[CustomFieldKeyHelper.StoreAutomaticUpdatesExcluded] = "true";
            else
                fields.Remove(CustomFieldKeyHelper.StoreAutomaticUpdatesExcluded);
            CustomFieldKeyHelper.ClearItchUpdateFields(fields);
            item.CustomFields = fields;
            workspace.MarkLibraryDirtyAndSaveSoon();
            workspace.RefreshActions();
            OnItchArchiveChanged(ItchUpdateTarget.Capture(item)?.Installation.StoreGameId);
            return;
        }

        if (excluded)
            item.CustomFields[CustomFieldKeyHelper.StoreAutomaticUpdatesExcluded] = "true";
        else
            item.CustomFields.Remove(CustomFieldKeyHelper.StoreAutomaticUpdatesExcluded);
        workspace.MarkLibraryDirtyAndSaveSoon();
        manager.SetAutomaticUpdateExcluded(item.Id, excluded);
        if (!excluded && item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreAvailableRevision, out var revision) &&
            !string.IsNullOrWhiteSpace(revision))
        {
            EnqueueKnownUpdate(item, revision);
        }
    }
}
