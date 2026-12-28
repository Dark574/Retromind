using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.GameSystems;
using Retromind.Services.Scrapers;
using Retromind.Views;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private static IDisposable BeginBusyCursor(Window owner)
        => new BusyCursorScope(owner);
    
    // --- Import Actions ---

    private async Task PublishStoreImportAsync(MediaNode targetNode, IReadOnlyList<MediaItem> itemsToAdd)
    {
        ApplyEffectiveParentalProtection(targetNode, itemsToAdd);

        await UiThreadHelper.InvokeAsync(() =>
        {
            InsertMediaItemsOptimized(targetNode.Items, itemsToAdd);
        });

        var lastItem = itemsToAdd[^1];
        _currentSettings.LastSelectedMediaId = lastItem.Id;
        _desktopContent.RememberNodeSelection(targetNode.Id, lastItem.Id);
        SaveSettingsOnly();

        if (IsNodeInCurrentView(targetNode))
            await UpdateContentAsync();

        await SaveData();
    }

    private async Task ImportRomsAsync(MediaNode? targetNode)
    {
        // Resolve target node
        if (targetNode == null) targetNode = SelectedNode;
        if (targetNode == null || CurrentWindow is not { } owner) return;
        
        // If the context menu was opened on a node that is ALSO the selected node, use the object reference to be safe
        if (SelectedNode != null && targetNode.Id == SelectedNode.Id && targetNode != SelectedNode) 
            targetNode = SelectedNode;

        var target = CaptureImportTarget(targetNode);
        if (target == null) return;
        var storageProvider = StorageProvider ?? owner.StorageProvider;
        var folders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Strings.Ctx_ImportRoms, 
            AllowMultiple = false
        });

        if (folders.Count == 0) return;
        var sourcePath = folders[0].Path.LocalPath;

        var options = new FolderImportOptionsViewModel();
        var optionsDialog = new FolderImportOptionsView { DataContext = options };
        if (!await optionsDialog.ShowDialog<bool>(owner)) return;

        var effectiveDefaultEmulatorId = ResolveEffectiveDefaultEmulatorId(targetNode);
        var defaultMediaType = string.IsNullOrWhiteSpace(effectiveDefaultEmulatorId)
            ? MediaType.Native
            : MediaType.Emulator;

        List<MediaItem> itemsToAdd = [];
        List<MediaItem> importedItems = [];
        ImportAssetScan? scan = null;
        using (var progressViewModel = new FolderImportProgressViewModel())
        {
            var progressDialog = new FolderImportProgressView
            {
                DataContext = progressViewModel
            };
            var dialogTask = progressDialog.ShowDialog(owner);
            var progress = new Progress<FolderImportProgress>(progressViewModel.Report);

            try
            {
                importedItems = await _importService.ImportFromFolderAsync(
                    sourcePath,
                    options.Extensions,
                    progress,
                    progressViewModel.Token,
                    includeFilesWithoutExtension: options.IncludeFilesWithoutExtension);

                if (importedItems.Count == 0)
                    return;

                var plan = FolderImportPlan.Create(importedItems, targetNode.Items);
                itemsToAdd = plan.NewItems;

                if (defaultMediaType == MediaType.Emulator)
                {
                    foreach (var item in itemsToAdd)
                        item.MediaType = MediaType.Emulator;
                }

                if (itemsToAdd.Count > 0)
                    scan = await ScanImportAssetsAsync(target, itemsToAdd, progress, progressViewModel.Token);
                progressViewModel.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (progressViewModel.Token.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                progressViewModel.MarkFinished();
                progressDialog.CompleteAndClose();
                await dialogTask;
            }
        }

        // A configured game system makes imported ROMs immediately eligible for
        // RetroAchievements identification. Cancellation only stops identification;
        // the selected files are still imported normally.
        if (itemsToAdd.Count > 0 && IsImportTargetCurrent(target))
            await IdentifyImportedRomsWithRetroAchievementsAsync(owner, targetNode, itemsToAdd);

        var targetChanged = false;
        var published = await UiThreadHelper.InvokeAsync(() =>
        {
            if (!IsImportTargetCurrent(target))
            {
                targetChanged = true;
                return false;
            }

            // Recheck the latest category contents before adding anything. A scan or
            // optional identification may have outlasted another edit to this category.
            var plan = FolderImportPlan.Create(importedItems, targetNode.Items);
            var newCandidates = plan.NewItems.ToHashSet();
            var newItems = new List<MediaItem>();
            var usePackaging = scan != null && scan.Rows.Count == newCandidates.Count &&
                scan.Rows.All(row => newCandidates.Contains(row.Item.Item)) && scan.IsCurrent(RootItems);
            foreach (var (candidate, assets) in scan?.Rows ?? [])
            {
                var item = candidate.Item;
                if (!newCandidates.Contains(item))
                    continue;
                AddScannedImportAssets(item, assets, usePackaging);
                newItems.Add(item);
            }
            if (newItems.Count == 0 && plan.DiscAdditions.Count == 0)
                return false;

            ApplyEffectiveParentalProtection(targetNode, newItems);
            InsertMediaItemsOptimized(targetNode.Items, newItems);
            foreach (var addition in plan.DiscAdditions)
                addition.Item.Files = [.. addition.Item.Files, .. addition.Files];
            _libraryTracker.MarkDirty();
            if (IsNodeInCurrentView(targetNode))
                UpdateContent();
            return true;
        });

        if (targetChanged)
            await ShowImportTargetChangedAsync(owner);
        else if (published)
            await SaveData();
    }

    private sealed record ImportTarget(List<MediaNode> Chain, List<string> Path);

    private sealed record ImportAssetScan(StartupAssetScanSnapshot[] Library,
        List<(StartupAssetScanSnapshot.ItemSnapshot Item, List<MediaAsset> Assets)> Rows)
    {
        internal bool IsCurrent(ObservableCollection<MediaNode> roots) =>
            StartupAssetScanSnapshot.IsLibraryCurrent(roots, Library) && Rows.All(row => row.Item.IsCurrent());
    }

    private async Task<ImportAssetScan> ScanImportAssetsAsync(ImportTarget target, IReadOnlyList<MediaItem> candidates,
        IProgress<FolderImportProgress>? progress = null, CancellationToken token = default)
    {
        var library = StartupAssetScanSnapshot.CaptureLibrary(RootItems, token);
        var category = library.FirstOrDefault(snapshot => ReferenceEquals(snapshot.Node, target.Chain[^1]));
        var items = candidates.Select(item => new StartupAssetScanSnapshot.ItemSnapshot(item)).ToArray();
        return await Task.Run(() =>
        {
            var scope = category == null ? null : StartupAssetScanSnapshot.CreatePackagingScope(
                _fileService, library, category, items, token);
            var rows = _fileService.ScanItemsAssets(items, item => item.Prefix, target.Path,
                progress, token, scope, item => item.DismissedPaths);
            return new ImportAssetScan(library, rows);
        }, token);
    }

    private static void AddScannedImportAssets(MediaItem item, List<MediaAsset> assets, bool acceptPackaging)
    {
        foreach (var asset in assets)
            if (acceptPackaging || !AssetNameHelper.IsPackagingImage(asset.Type))
                item.Assets.Add(asset);
    }

    private ImportTarget? CaptureImportTarget(MediaNode node)
    {
        var chain = PathHelper.GetNodeChain(node, RootItems);
        return chain.Count == 0 ? null : new ImportTarget(chain, chain.Select(ancestor => ancestor.Name).ToList());
    }

    private bool IsImportTargetCurrent(ImportTarget target)
    {
        if (_libraryLoadFailed || !_libraryTracker.IsTracking || _metadataBackups.RequiresRestart)
            return false;
        var chain = PathHelper.GetNodeChain(target.Chain[^1], RootItems);
        return chain.SequenceEqual(target.Chain) && chain.Select(node => node.Name).SequenceEqual(target.Path);
    }

    private static Task ShowImportTargetChangedAsync(Window owner) => owner.IsVisible
        ? ShowInfoDialog(owner, T("FolderImport.TargetChanged",
            "The target category changed while the import was running. Select the destination and import again."))
        : Task.CompletedTask;
    
    private async Task ImportSteamAsync(MediaNode? targetNode)
    {
        if (targetNode == null) targetNode = SelectedNode;
        if (targetNode == null || CurrentWindow is not { } owner) return;

        var discoveredSteamApps = new List<string>();
        var items = await _storeService.ImportSteamGamesAsync(discoveredSteamAppsPaths: discoveredSteamApps);
        if (items.Count == 0)
        {
            var tryManual = await ShowConfirmDialog(owner, Strings.Dialog_NoSteamGamesFound_SelectPath);
            if (!tryManual) return;

            var storageProvider = StorageProvider ?? owner.StorageProvider;
            var folders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Strings.Dialog_SelectSteamLibraryFolder,
                AllowMultiple = false
            });

            if (folders.Count == 0) return;
            var manualPath = folders[0].Path.LocalPath;
            discoveredSteamApps.Clear();
            items = await _storeService.ImportSteamGamesAsync(manualPath, discoveredSteamApps);

            if (items.Count == 0)
            {
                await ShowConfirmDialog(owner, Strings.Dialog_NoSteamGamesFound);
                return;
            }
        }

        var message = string.Format(Strings.Dialog_ConfirmImportSteamFormat, items.Count, targetNode.Name);
        if (!await ShowConfirmDialog(owner, message))
            return;

        StoreSteamLibraryPaths(discoveredSteamApps);

        var itemsToAdd = GetNewSteamImportItems(items, targetNode.Items);

        if (itemsToAdd.Count == 0) return;

        ApplyEffectiveDefaultEmulator(targetNode, itemsToAdd);
        ApplyEffectiveParentalProtection(targetNode, itemsToAdd);

        await UiThreadHelper.InvokeAsync(() =>
        {
            InsertMediaItemsOptimized(targetNode.Items, itemsToAdd);

            if (IsNodeInCurrentView(targetNode))
                UpdateContent();
        });

        await SaveData();
    }

    internal static List<MediaItem> GetNewSteamImportItems(
        IEnumerable<MediaItem> importedItems, IEnumerable<MediaItem> existingItems) =>
        importedItems.Where(item => !existingItems.Any(existing => StoreGameIdentityHelper.IsSameGame(existing, item)))
            .ToList();

    private void StoreSteamLibraryPaths(IEnumerable<string> steamAppsPaths)
    {
        if (steamAppsPaths == null)
            return;

        _currentSettings.SteamLibraryPaths ??= new List<string>();

        var existing = new HashSet<string>(
            _currentSettings.SteamLibraryPaths,
            FileSystemPathIdentity.Comparer);
        var changed = false;

        foreach (var path in steamAppsPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch
            {
                continue;
            }

            if (existing.Add(fullPath))
            {
                _currentSettings.SteamLibraryPaths.Add(fullPath);
                changed = true;
            }
        }

        if (changed)
            SaveSettingsOnly();
    }

    // --- Media & Scraping Actions ---

    private async Task AddMediaAsync(MediaNode? node)
    {
        var targetNode = node ?? SelectedNode;
        if (SelectedNode != null && targetNode != null && targetNode.Id == SelectedNode.Id && targetNode != SelectedNode)
            targetNode = SelectedNode;

        if (targetNode == null || CurrentWindow is not { } owner) return;

        var target = CaptureImportTarget(targetNode);
        if (target == null) return;
        var setup = CreateLocalMediaSetup(targetNode);
        var view = new LocalMediaSetupView { DataContext = setup };
        if (!await view.OpenAsync(owner, StorageProvider))
            return;

        if (setup.Batch is not { } batch)
        {
            await AddSelectedLocalMediaAsync(owner, setup);
            return;
        }
        var result = batch.Files;

        var effectiveDefaultEmulatorId = ResolveEffectiveDefaultEmulatorId(targetNode);
        var defaultMediaType = string.IsNullOrWhiteSpace(effectiveDefaultEmulatorId)
            ? MediaType.Native
            : MediaType.Emulator;

        // 1) Build new items (UI-free)
        var itemsToAdd = new List<MediaItem>(result.Count);

        var usePortablePaths = _currentSettings.PreferPortableLaunchPaths;

        if (result.Count > 1)
        {
            var combine = await ShowConfirmDialog(owner,
                string.Format(Strings.Dialog_ConfirmCombineMultiDiscFormat, result.Count));

            if (combine)
            {
                var first = result[0];
                var rawTitle = Path.GetFileNameWithoutExtension(first.Name);
                var title = await PromptForName(
                    owner,
                    $"{Strings.Common_Title} '{first.Name}':",
                    initialText: rawTitle);
                if (title == null) return;
                if (string.IsNullOrWhiteSpace(title)) title = rawTitle;

                // Build file refs with "smart" disc detection from filenames
                var temp = result
                    .Select(f =>
                    {
                        var baseName = Path.GetFileNameWithoutExtension(f.Name);
                        var (_, idx, label) = MultiDiscFileNameHelper.Parse(baseName);
                        return (File: f, Index: idx, Label: label);
                    })
                    .ToList();

                // Stable ordering: Index ascending when available, else by filename
                var ordered = temp
                    .OrderBy(x => x.Index ?? int.MaxValue)
                    .ThenBy(x => x.File.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var files = new List<MediaFileRef>(ordered.Count);
                for (int i = 0; i < ordered.Count; i++)
                {
                    var fallbackIndex = i + 1;
                    var rawPath = ordered[i].File.Path.LocalPath;
                    var storedPath = rawPath;
                    var storedKind = MediaFileKind.Absolute;

                    if (usePortablePaths &&
                        PortablePathHelper.TryMakeDataRelativeIfInsideDataRoot(rawPath, out var relativePath))
                    {
                        storedPath = relativePath;
                        storedKind = MediaFileKind.LibraryRelative;
                    }

                    files.Add(new MediaFileRef
                    {
                        Kind = storedKind,
                        Path = storedPath,
                        Index = ordered[i].Index ?? fallbackIndex,
                        Label = ordered[i].Label ?? $"Disc {fallbackIndex}"
                    });
                }

                itemsToAdd.Add(new MediaItem
                {
                    Title = title,
                    Files = files,
                    MediaType = defaultMediaType
                });
            }
            else
            {
                foreach (var file in result)
                {
                    var rawTitle = Path.GetFileNameWithoutExtension(file.Name);
                    var title = await PromptForName(
                        owner,
                        $"{Strings.Common_Title} '{file.Name}':",
                        initialText: rawTitle);
                    if (title == null) return;
                    if (string.IsNullOrWhiteSpace(title)) title = rawTitle;
                    var rawPath = file.Path.LocalPath;
                    var storedPath = rawPath;
                    var storedKind = MediaFileKind.Absolute;

                    if (usePortablePaths &&
                        PortablePathHelper.TryMakeDataRelativeIfInsideDataRoot(rawPath, out var relativePath))
                    {
                        storedPath = relativePath;
                        storedKind = MediaFileKind.LibraryRelative;
                    }

                    itemsToAdd.Add(new MediaItem
                    {
                        Title = title,
                        Files = new List<MediaFileRef>
                        {
                            new()
                            {
                                Kind = storedKind,
                                Path = storedPath,
                                Index = 1,
                                Label = "Disc 1"
                            }
                        },
                        MediaType = defaultMediaType
                    });
                }
            }
        }

        if (itemsToAdd.Count == 0) return;
        await PublishAddedMediaAsync(owner, target, itemsToAdd);
    }

    private async Task<bool> PublishAddedMediaAsync(Window owner, ImportTarget target, List<MediaItem> itemsToAdd)
    {
        var targetNode = target.Chain[^1];

        var scanned = await ScanImportAssetsAsync(target, itemsToAdd);

        var published = await UiThreadHelper.InvokeAsync(() =>
        {
            if (!IsImportTargetCurrent(target))
                return false;
            var usePackaging = scanned.IsCurrent(RootItems);
            foreach (var (candidate, assets) in scanned.Rows)
                AddScannedImportAssets(candidate.Item, assets, usePackaging);
            ApplyEffectiveParentalProtection(targetNode, itemsToAdd);
            InsertMediaItemsOptimized(targetNode.Items, itemsToAdd);
            return true;
        });
        if (!published)
        {
            await ShowImportTargetChangedAsync(owner);
            return false;
        }

        // Remember the original category without overwriting a different current selection.
        var lastItem = itemsToAdd[^1];
        _desktopContent.RememberNodeSelection(targetNode.Id, lastItem.Id);
        if (ReferenceEquals(SelectedNode, targetNode))
        {
            _currentSettings.LastSelectedMediaId = lastItem.Id;
            SaveSettingsOnly();
        }
        
        // 5) Refresh the central view only if this node is currently shown
        if (IsNodeInCurrentView(targetNode))
        {
            // Wait until SelectedNodeContent is actually rebuilt
            await UpdateContentAsync();
        }

        // 6) Persist to disk (library + settings)
        return await SaveData();
    }

    private async Task AddEmptyMediaAsync(MediaNode? node)
    {
        var targetNode = node ?? SelectedNode;
        if (SelectedNode != null && targetNode != null && targetNode.Id == SelectedNode.Id && targetNode != SelectedNode)
            targetNode = SelectedNode;

        if (targetNode == null || CurrentWindow is not { } owner)
            return;

        var title = await PromptForName(
            owner,
            Strings.Dialog_EnterName_Message,
            input => string.IsNullOrWhiteSpace(input)
                ? new NamePromptViewModel.NamePromptValidationResult(
                    false,
                    Strings.Dialog_NamePrompt_EmptyName)
                : new NamePromptViewModel.NamePromptValidationResult(true));

        if (string.IsNullOrWhiteSpace(title))
            return;

        var effectiveDefaultEmulatorId = ResolveEffectiveDefaultEmulatorId(targetNode);
        var item = new MediaItem
        {
            Title = title.Trim(),
            Files = new List<MediaFileRef>(),
            MediaType = string.IsNullOrWhiteSpace(effectiveDefaultEmulatorId)
                ? MediaType.Native
                : MediaType.Emulator
        };

        ApplyEffectiveParentalProtection(targetNode, [item]);

        await UiThreadHelper.InvokeAsync(() =>
        {
            InsertMediaItemsOptimized(targetNode.Items, [item]);
        });

        _currentSettings.LastSelectedMediaId = item.Id;
        _desktopContent.RememberNodeSelection(targetNode.Id, item.Id);
        SaveSettingsOnly();

        if (IsNodeInCurrentView(targetNode))
            await UpdateContentAsync();

        await SaveData();
    }

    private MediaItem? _assetEditorItem;

    private async Task EditMediaAsync(MediaItem? item)
    {
        if (item == null || CurrentWindow is not { } owner) return;
        
        var inherited = FindInheritedEmulator(item);
        
        // Find parent node to build the correct path for the FileService (organization)
        var parentNode = FindParentNode(RootItems, item);
        var nodePath = parentNode != null 
            ? PathHelper.GetNodePath(parentNode, RootItems) 
            : new List<string>();

        // Inject FileService and NodePath
        var editVm = new EditMediaViewModel(
            item,
            _currentSettings,
            _fileService,
            _winetricksService,
            nodePath,
            _retroAchievementsGameIdentificationService,
            inherited,
            RootItems,
            parentNode,
            gogLink: dialogOwner => _gogWorkflow.LinkMediaItemToGogAsync(item, dialogOwner),
            epicLink: dialogOwner => _epicWorkflow.LinkMediaItemToEpicAsync(item, dialogOwner),
            gogInstallOrReinstall: dialogOwner =>
                _gogWorkflow.RunGogInstallFromEditorAsync(item, dialogOwner, requireAvailableUpdate: false),
            gogCheckUpdates: dialogOwner => _gogWorkflow.CheckGogUpdatesNowAsync(item, dialogOwner),
            gogUpdate: dialogOwner =>
                _gogWorkflow.RunGogInstallFromEditorAsync(item, dialogOwner, requireAvailableUpdate: true),
            gogUninstall: dialogOwner => _gogWorkflow.RunGogUninstallAsync(item, dialogOwner),
            gogManageDlcs: dialogOwner => _gogWorkflow.ShowGogDlcManagerAsync(item, dialogOwner),
            epicInstall: dialogOwner => _epicWorkflow.RunEpicInstallFromEditorAsync(item, dialogOwner),
            epicCheckUpdates: dialogOwner => _epicWorkflow.CheckEpicUpdatesNowAsync(item, dialogOwner),
            epicUpdate: dialogOwner => _epicWorkflow.RunEpicMaintenanceFromEditorAsync(item, dialogOwner, repair: false),
            epicRepair: dialogOwner => _epicWorkflow.RunEpicMaintenanceFromEditorAsync(item, dialogOwner, repair: true),
            epicUninstall: dialogOwner => _epicWorkflow.RunEpicUninstallAsync(item, dialogOwner),
            epicManageDlcs: dialogOwner => _epicWorkflow.ShowEpicDlcManagerAsync(item, dialogOwner),
            viewLastLaunchLog: dialogOwner => ShowLastLaunchLogAsync(item, dialogOwner),
            hasLastLaunchLog: _launchLogService.HasLog(item.Id),
            itchLink: dialogOwner => _itchWorkflow.LinkAsync(item, dialogOwner),
            itchUninstall: dialogOwner => _itchWorkflow.RunUninstallAsync(item, dialogOwner))
        { 
            StorageProvider = StorageProvider ?? owner.StorageProvider 
        };
        if (_desktopContent.ShelfPreferences is { } preferences)
            editVm.ConfigureShelfEditor(preferences, IsParentalFilterActive && item.IsProtected);
        editVm.PersistArtworkEdit = edit => _metadataBackups.RequiresRestart
            ? Task.FromResult(false)
            : _libraryTracker.CommitShelfEditAsync(() => new(new Dictionary<MediaItem, ShelfPackaging?>(), Artwork: edit));
        
        var dialog = new EditMediaView { DataContext = editVm };
        
        // bool? so that "X" (no result) remains clearly identifiable
        bool? result;
        _assetEditorItem = item;
        try { result = await dialog.ShowDialog<bool?>(owner); }
        finally { _assetEditorItem = null; }
        
        if (result == true)
        {
            if (!editVm.ArtworkEditPersisted)
            {
                _libraryTracker.MarkDirty();
                if (editVm.ShelfEditor?.BuildPatch() is { HasChanges: true } packaging &&
                    !await CommitShelfEditAsync(owner, () => ItemPackagingEdit([item], packaging)))
                    return;
            }
            var saved = await SaveDataAndReleaseAssetsAsync(editVm.SavedAssetRemovals);
            if (saved && !editVm.ArtworkEditPersisted)
            {
                MediaArtworkEdit.InvalidateImages(item.Assets.Where(asset => asset.Type is AssetType.Cover or
                    AssetType.Box3D or AssetType.CoverSpine or AssetType.CoverBack));
                item.NotifyAssetPathsChanged();
            }

            if (parentNode != null)
                await RefreshItemPresentationAsync(parentNode);
        }
    }

    private async Task RefreshItemPresentationAsync(MediaNode parentNode)
    {
        if (_desktopContent.SearchArea is { } searchVm)
        {
            searchVm.RefreshResults();
            return;
        }

        var mediaVm = _desktopContent.MediaArea;
        var selectedNode = SelectedNode;
        if (mediaVm == null ||
            selectedNode == null ||
            !IsNodeInCurrentView(parentNode))
        {
            return;
        }

        var items = await DesktopMediaProjectionBuilder.CollectItemsAsync(
            selectedNode, IsParentalFilterActive, CancellationToken.None);

        await UiThreadHelper.InvokeAsync(() =>
        {
            if (ReferenceEquals(_desktopContent.MediaArea, mediaVm) &&
                ReferenceEquals(SelectedNode, selectedNode))
            {
                mediaVm.RefreshItems(items);
            }
        });
    }

    private async Task ScrapeMediaAsync(MediaItem? item)
    {
        if (item == null || CurrentWindow is not { } owner) return;

        var parentNode = FindParentNode(RootItems, item);
        if (parentNode == null) return;

        var itemId = item.Id;
        var gameSystemId = GameSystemResolver.ResolveForItem(item, parentNode, RootItems);
        var launchPath = item.GetPrimaryLaunchPath();
        var manualImportSettings = new ScraperImportSettings
        {
            ExistingDataMode = ScraperExistingDataMode.OverwriteAlways,
            AppendAssetsDuringBulkScrape = true,
            ImportVideo = true,
            ImportManuals = true
        };

        var vm = new ScrapeDialogViewModel(
            item,
            _currentSettings,
            _metadataService,
            gameSystemId,
            launchPath);
        using (vm)
        {
            vm.OnResultSelectedAsync += async result =>
            {
                if (_metadataBackups.RequiresRestart || item.Id != itemId ||
                    !ReferenceEquals(FindParentNode(RootItems, item), parentNode) ||
                    GameSystemResolver.ResolveForItem(item, parentNode, RootItems) != gameSystemId ||
                    !FileSystemPathIdentity.Equals(item.GetPrimaryLaunchPath(), launchPath))
                    throw new InvalidOperationException(T("ScrapeDialog.TargetChanged",
                        "The game or its category has changed. Open the scraper again."));

                var nodePath = PathHelper.GetNodePath(parentNode, RootItems);
                var previousAssetCount = item.Assets.Count;
                var changed = ScrapedMetadataApplier.Apply(item, result, manualImportSettings);
                try
                {
                    var assets = await _scrapedAssetImporter.ImportAsync(
                        item, result, nodePath, manualImportSettings, appendAssetsWhenTypeExists: true);
                    changed |= assets.Changed;
                    if (assets.DocumentImportError is { } documentError)
                        throw new InvalidOperationException(string.Format(T("ScrapeDialog.DocumentImportFailed",
                            "{0}\nOther changes are retained. See the diagnostic log for details."), documentError));
                }
                finally
                {
                    if (changed || item.Assets.Count != previousAssetCount)
                    {
                        _libraryTracker.MarkDirty();
                        await SaveData();
                    }
                }
            };

            var dialog = new ScrapeDialogView { DataContext = vm };
            vm.RequestClose += dialog.Close;
            await dialog.ShowDialog(owner);
        }
    }

    private async Task ScrapeNodeAsync(MediaNode? node)
    {
        if (SelectedNode != null && node != null && node.Id == SelectedNode.Id && node != SelectedNode) node = SelectedNode;
        if (node == null) node = SelectedNode;
        if (node == null || CurrentWindow is not { } owner) return;
        var importSettings = GetScraperImportSettings();

        var vm = new BulkScrapeViewModel(node, _currentSettings, _metadataService, RootItems);
        var dialog = new BulkScrapeView { DataContext = vm };
        vm.OnBeforeStartAsync = async () =>
        {
            if (!_metadataBackups.ShouldCreateAutomaticBackup(MetadataBackupReason.BeforeBulkScrape))
                return true;

            try
            {
                await _metadataBackups.CreateBackupAsync(MetadataBackupReason.BeforeBulkScrape);
                return true;
            }
            catch (Exception ex)
            {
                var format = T(
                    "MetadataBackup.BeforeBulkScrapeFailedFormat",
                    "The bulk scrape was not started because the safety backup could not be created.\n\n{0}");
                if (!dialog.IsVisible)
                    return false;
                await ShowInfoDialog(dialog, string.Format(format, ex.Message));
                return false;
            }
        };
        vm.OnItemScrapedAsync = async (item, result) =>
        {
            var parent = FindParentNode(RootItems, item);
            if (parent == null) return BulkScrapeImportOutcome.Failed;
            var nodePath = PathHelper.GetNodePath(parent, RootItems);
    
            var changed = false;
            var failedAssets = new List<AssetType>();

            if (ScrapedMetadataApplier.Apply(item, result, importSettings))
                changed = true;

            var assets = await _scrapedAssetImporter.ImportAsync(
                    item,
                    result,
                    nodePath,
                    importSettings,
                    appendAssetsWhenTypeExists: importSettings.AppendAssetsDuringBulkScrape,
                    onAssetImportFailed: failedAssets.Add);
            if (assets.Changed)
                changed = true;
            
            if (changed)
                _libraryTracker.MarkDirty();

            if (assets.DocumentImportError is { } documentError)
                throw new InvalidOperationException(string.Format(T("ScrapeDialog.DocumentImportFailed",
                    "{0}\nOther changes are retained. See the diagnostic log for details."), documentError));
            if (failedAssets.Count > 0)
                throw new InvalidOperationException(string.Format(T("BulkScrape.AssetImportFailed",
                    "At least one selected asset could not be imported: {0}. Other changes are retained."),
                    string.Join(", ", failedAssets)));
            return changed ? BulkScrapeImportOutcome.Imported : BulkScrapeImportOutcome.Skipped;
        };
    
        await dialog.ShowDialog(owner);
        // Closing cancels new work; an already running asset callback must finish before its changes are saved.
        if (vm.StartCommand.ExecutionTask is { } runningScrape)
            await runningScrape;
        await SaveData();
        if (IsNodeInCurrentView(node)) UpdateContent();
    }

    private ScraperImportSettings GetScraperImportSettings()
    {
        _currentSettings.ScraperImport ??= new ScraperImportSettings();
        return _currentSettings.ScraperImport;
    }

    private EmulatorConfig? FindInheritedEmulator(MediaItem item)
    {
        var parentNode = FindParentNode(RootItems, item);
        if (parentNode == null) return null;
        var nodeChain = PathHelper.GetNodeChain(parentNode, RootItems, matchById: true);
        nodeChain.Reverse();
        foreach (var node in nodeChain)
            if (!string.IsNullOrEmpty(node.DefaultEmulatorId))
                return _currentSettings.Emulators.FirstOrDefault(e => e.Id == node.DefaultEmulatorId);
        return null;
    }

    private string? ResolveEffectiveDefaultEmulatorId(MediaNode targetNode)
    {
        var chain = PathHelper.GetNodeChain(targetNode, RootItems, matchById: true);
        chain.Reverse();
        return chain.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n.DefaultEmulatorId))?.DefaultEmulatorId;
    }

    private void ApplyEffectiveDefaultEmulator(MediaNode targetNode, IEnumerable<MediaItem> items)
    {
        var effectiveDefaultEmulatorId = ResolveEffectiveDefaultEmulatorId(targetNode);
        if (string.IsNullOrWhiteSpace(effectiveDefaultEmulatorId))
            return;

        foreach (var item in items)
        {
            if (item.MediaType != MediaType.Native)
                continue;

            if (!string.IsNullOrWhiteSpace(item.EmulatorId))
                continue;

            if (!string.IsNullOrWhiteSpace(item.LauncherPath))
                continue;

            item.MediaType = MediaType.Emulator;
        }
    }

    private async Task RescanAllAssetsAsync(CancellationToken cancellationToken)
    {
        var changed = false;
        try
        {
            var (library, version) = await Dispatcher.UIThread.InvokeAsync(() =>
                    (StartupAssetScanSnapshot.CaptureLibrary(RootItems, cancellationToken), _libraryTracker.DirtyVersion),
                DispatcherPriority.Background, cancellationToken).GetTask().ConfigureAwait(false);
            var scans = await Task.Run(() =>
            {
                var scope = StartupAssetScanSnapshot.CreatePackagingScope(_fileService, library, null, [], cancellationToken);
                return library.Select(snapshot => (Snapshot: snapshot, Rows: _fileService.ScanItemsAssets(snapshot.Items,
                    item => item.Prefix, snapshot.NodePath, cancellationToken: cancellationToken,
                    packagingScope: scope, getDismissedPaths: item => item.DismissedPaths))).ToArray();
            }, cancellationToken).ConfigureAwait(false);

            var acceptPackaging = await Dispatcher.UIThread.InvokeAsync(() =>
                    _libraryTracker.DirtyVersion == version && StartupAssetScanSnapshot.IsLibraryCurrent(RootItems, library),
                DispatcherPriority.Background, cancellationToken).GetTask().ConfigureAwait(false);
            foreach (var (snapshot, rows) in scans)
            {
                for (var start = 0; start < rows.Count; start += StartupAssetScanSnapshot.ApplyBatchSize)
                {
                    var applied = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_libraryTracker.DirtyVersion != version)
                            return false;
                        return snapshot.ApplyBatch(RootItems, rows, start, cancellationToken, acceptPackaging, _assetEditorItem);
                    }, DispatcherPriority.Background, cancellationToken).GetTask().ConfigureAwait(false);
                    changed |= applied;
                }
            }
        }
        finally
        {
            // An earlier batch may already have changed the tree when cancellation or IO failure occurs.
            if (changed)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (Volatile.Read(ref _cleanupOnce) == 0)
                        _libraryTracker.MarkDirty();
                }, DispatcherPriority.Background);
        }

    }
}
