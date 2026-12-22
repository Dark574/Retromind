using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services;
using Retromind.Services.Scrapers;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopItchWorkflow(DesktopStoreWorkspace workspace, ItchProvider? provider, ScrapedAssetImporter? assets,
    Retromind.Services.Downloads.DownloadManagerService downloads, IErrorService errors)
    : DesktopStoreWorkflow(workspace)
{
    internal ItchProvider? UpdateProvider => provider;

    internal bool CanLink(MediaItem? item) => item != null && !item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreItchArchiveProduct) && !IsLaunchInProgress && !IsMultiSelectModeActive &&
        StoreLinkChangeService.GetBlockReason(item, StoreProviderIds.Itch) is
            StoreLinkChangeBlockReason.None or StoreLinkChangeBlockReason.ManagedInstallation;

    internal async Task LinkFromContextAsync(MediaItem? item)
    {
        if (item != null && CurrentWindow is { } owner && CanLink(item))
            await LinkAsync(item, owner);
    }

    internal async Task ImportAsync(MediaNode? node)
    {
        if (node == null || CurrentWindow is not { } owner)
            return;
        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return;

        // The media context menu supplies the displayed projection of the library category.
        var target = ResolveImportTarget(node);
        if (target == null)
        {
            await ShowImportTargetChangedAsync(owner);
            return;
        }

        var selection = await PickAsync(owner);
        if (selection == null)
            return;
        if (!ReferenceEquals(target, ResolveImportTarget(target)))
        {
            await ShowImportTargetChangedAsync(owner);
            return;
        }

        var existing = BuildStoreUsageCountByGameId(StoreProviderIds.Itch).Keys.ToHashSet(StringComparer.Ordinal);
        var selected = selection.Where(game => existing.Add(game.StoreGameId)).ToArray();
        if (selected.Length == 0)
            return;

        var items = Array.ConvertAll(selected, CreateItem);
        await Workspace.PublishImportAsync(target, items);
        if (assets == null || !selected.Any(game => game.CoverUri != null))
            return;

        var nodePath = PathHelper.GetNodePath(target, RootItems);
        using var coverProgress = new FolderImportProgressViewModel(T("Itch.Import.Covers", "Import itch.io covers"),
            T("Itch.Import.CoversHint", "The selected titles have been added to the library."), T("Itch.Import.Covers", "Import itch.io covers"));
        var coverDialog = new FolderImportProgressView { DataContext = coverProgress };
        var coverTask = coverDialog.ShowDialog(owner);
        var changed = false;
        try
        {
            for (var i = 0; i < items.Length; i++)
            {
                coverProgress.Token.ThrowIfCancellationRequested();
                if (selected[i].CoverUri is { } cover)
                {
                    coverProgress.DetailText = items[i].Title;
                    changed |= await assets.ImportCoverAsync(cover, items[i], nodePath, coverProgress.Token);
                }
            }
        }
        catch (OperationCanceledException) when (coverProgress.Token.IsCancellationRequested) { }
        finally
        {
            coverProgress.MarkFinished();
            coverDialog.CompleteAndClose();
            await coverTask;
            if (changed)
            {
                Workspace.MarkLibraryDirty();
                await SaveData();
                await RefreshItemPresentationAsync(target);
            }
        }
    }

    internal MediaNode? ResolveImportTarget(MediaNode node) =>
        PathHelper.GetNodeChain(node, RootItems, matchById: true).LastOrDefault();

    private static Task ShowImportTargetChangedAsync(Window owner) => owner.IsVisible
        ? ShowInfoDialog(owner, T("FolderImport.TargetChanged",
            "The target category changed while the import was running. Select the destination and import again."))
        : Task.CompletedTask;

    internal async Task<bool> LinkAsync(MediaItem item, Window owner)
    {
        if (!await CanChangeStoreLinkAsync(item, StoreProviderIds.Itch, "itch.io", owner))
            return false;
        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return false;

        var selected = (await PickAsync(owner, item))?.SingleOrDefault();
        if (selected == null)
            return false;
        var currentStore = StoreProviderBadgeHelper.GetToolTip(item);
        var confirmation = currentStore == null
            ? string.Format(T("Itch.Link.Confirm",
                "Link this item to '{0}' on itch.io? Files, launch settings and existing media will be kept."), selected.Title)
            : string.Format(T("Store.Link.SwitchConfirmFormat",
                "Change the store association from {0} to {1} title '{2}'?\n\nThe current files and launch settings remain unchanged. The Retromind library item, media and metadata are preserved."),
                currentStore, "itch.io", selected.Title);
        if (!await ShowConfirmDialog(owner, confirmation))
            return false;

        var node = Workspace.FindParentNode(item);
        if (node == null || BuildStoreUsageCountExcludingItem(StoreProviderIds.Itch, item).ContainsKey(selected.StoreGameId) ||
            StoreLinkChangeService.GetBlockReason(item, StoreProviderIds.Itch) != StoreLinkChangeBlockReason.None)
            return false;
        try
        {
            await StoreLinkChangeService.ApplyAndSaveAsync(item,
                BuildFields(item.CustomFields, selected),
                SaveData, Workspace.MarkLibraryDirty, ItchIntegrationViewModel.TextFor(ItchFailure.Storage));
        }
        catch (System.IO.IOException)
        {
            await ShowInfoDialog(owner, T("Itch.Link.SaveFailed", "The itch.io link could not be saved."));
            return false;
        }

        NotifyPlayAvailabilityChanged();
        await RefreshItemPresentationAsync(node);
        return true;
    }

    private async Task<IReadOnlyList<StoreGameRecord>?> PickAsync(Window owner, MediaItem? linking = null)
    {
        var snapshot = await LoadAsync(owner);
        if (snapshot == null)
            return null;
        var catalog = snapshot.Value.Catalog;
        var notices = new List<string>(3);
        if (catalog.IsOffline && catalog.Games.Count > 0)
            notices.Add(T("Itch.Library.Offline", "Offline · showing previously loaded titles and access information."));
        if (catalog.CollectionAccessDenied)
            notices.Add(ItchIntegrationViewModel.TextFor(ItchFailure.CollectionsDenied));
        if (catalog.CollectionLimitReached)
            notices.Add(T("Itch.Collections.Limit", "Butler can read up to 2,000 titles per collection. A collection may be incomplete."));
        if (catalog.IsPartial && !catalog.CollectionAccessDenied && !catalog.CollectionLimitReached)
            notices.Add(T("Itch.Library.Partial", "Some collections or bundles could not be read."));
        if (catalog.Games.Count == 0)
        {
            await ShowInfoDialog(owner, notices.Count > 0 ? string.Join("\n", notices) : catalog.IsOffline
                ? T("Itch.Library.NoCache", "There is no saved itch.io catalog to show offline.")
                : T("Itch.Library.Empty", "No itch.io titles were found."));
            return null;
        }

        var usage = linking == null ? BuildStoreUsageCountByGameId(StoreProviderIds.Itch)
            : BuildStoreUsageCountExcludingItem(StoreProviderIds.Itch, linking);
        using var picker = new GogPickerDialogViewModel(catalog.Games, usage.Keys.ToHashSet(StringComparer.Ordinal), usage,
            singleSelection: linking != null, initialSearchText: linking?.Title, providerId: StoreProviderIds.Itch,
            providerDisplayName: "itch.io", catalogNotice: notices.Count > 0 ? string.Join("\n", notices) : null);
        var dialog = new GogPickerDialogView { DataContext = picker };
        picker.RequestClose += accepted => dialog.Close(accepted);
        return await dialog.ShowDialog<bool>(owner) && snapshot.Value.Revision == provider!.AccountRevision
            ? picker.GetSelectedGames() : null;
    }

    private async Task<(ItchCatalogSnapshot Catalog, long Revision)?> LoadAsync(Window owner)
    {
        if (provider == null || !ItchButler.IsAvailable)
        {
            await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(ItchFailure.Unavailable));
            return null;
        }

        ItchFailure? failure = null;
        using (var vm = new FolderImportProgressViewModel(T("Itch.Import.Title", "itch.io library"),
                   T("Itch.Import.Description", "Reading your itch.io catalog."), T("Itch.Import.Loading", "Loading titles...")))
        {
            var dialog = new FolderImportProgressView { DataContext = vm };
            var dialogTask = dialog.ShowDialog(owner);
            try
            {
                var revision = provider.AccountRevision;
                var progress = new Progress<int>(count => vm.DetailText = string.Format(T("Itch.Import.Count", "{0:N0} titles found"), count));
                var catalog = await provider.GetCatalogAsync(progress, vm.Token);
                vm.Token.ThrowIfCancellationRequested();
                return (catalog, revision);
            }
            catch (OperationCanceledException) when (vm.Token.IsCancellationRequested) { }
            catch (ItchException ex) { failure = ex.Failure; }
            finally
            {
                vm.MarkFinished();
                dialog.CompleteAndClose();
                await dialogTask;
            }
        }
        if (failure != null)
        {
            var message = failure == ItchFailure.SignedOut
                ? T("Itch.Import.SignInRequired", "Sign in to itch.io in Settings → Integrations before importing.")
                : ItchIntegrationViewModel.TextFor(failure.Value);
            await ShowInfoDialog(owner, message);
        }
        return null;
    }

    internal static MediaItem CreateItem(StoreGameRecord game) => new()
    {
        Title = string.IsNullOrWhiteSpace(game.Title) ? $"itch.io {game.StoreGameId}" : game.Title,
        Description = game.Description ?? string.Empty,
        Platform = game.Platform,
        Source = "itch.io",
        MediaType = MediaType.Command,
        CustomFields = BuildFields(new Dictionary<string, string>(StringComparer.Ordinal), game)
    };

    internal static Dictionary<string, string> BuildFields(IReadOnlyDictionary<string, string> previous, StoreGameRecord game)
    {
        var fields = StoreLinkChangeService.BuildChangedFields(previous, StoreProviderIds.Itch, game.StoreGameId);
        if (game.Collections.Count > 0)
            fields[CustomFieldKeyHelper.StoreItchCollectionIds] = JsonSerializer.Serialize(game.Collections.Select(collection => collection.Id).Order());
        if (game.Availability != StoreGameAvailability.Unknown)
            fields[CustomFieldKeyHelper.StoreItchAvailability] = game.Availability.ToString();
        return fields;
    }
}
