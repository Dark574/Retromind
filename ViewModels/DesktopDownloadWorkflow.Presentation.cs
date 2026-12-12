using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow
{
    private Window? _downloadWindow;
    private Window? _gogArchiveWindow;

    internal void ShowDownloads(MediaItem? selected)
    {
        if (_downloadWindow is { } existing)
        {
            existing.Activate();
            return;
        }
        if (workspace.GetWindow() is not { } owner)
            return;

        var titles = AllItems().GroupBy(item => item.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Title, StringComparer.Ordinal);
        var dialog = new DownloadManagerView();
        var viewModel = new DownloadManagerViewModel(manager,
            id => titles.GetValueOrDefault(id) ?? AllItems().FirstOrDefault(item => item.Id == id)?.Title,
            selected, () => selected == null || workspace.FindParentNode(selected) == null ? null : StoreFor(selected),
            IsExcluded, SetExcluded, message => DesktopDialogs.ShowConfirmAsync(dialog, message),
            () => ShowGogArchive(dialog), () => ShowUpdates(dialog), GetPreparedDlcProducts);
        dialog.DataContext = viewModel;
        _downloadWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            viewModel.Dispose();
            _downloadWindow = null;
        };
        dialog.Show(owner);
    }

    internal void ShowGogArchive(Window owner, bool showLocalCheck = false)
    {
        if (_gogArchiveWindow is { } existing)
        {
            if (showLocalCheck && existing.DataContext is GogArchiveInventoryViewModel archive)
                archive.SetLocalArchiveCheck(libraryHealth?.LastArchiveCheck, show: true);
            existing.Activate();
            return;
        }
        if (gogArchive == null)
            return;
        var dialog = new GogArchiveInventoryView();
        var model = new GogArchiveInventoryViewModel(gogArchive, () => workspace.Settings.Downloads ?? new DownloadSettings(),
            dialog.ChooseFolderAsync, message => DesktopDialogs.ShowConfirmAsync(dialog, message),
            manifestStore: _cleanupArchive, enqueueArchive: manager.EnqueueArchives, runCleanup: RunReviewedCleanupAsync,
            downloadInstaller: (productId, known) => ShowInstallerPicker(dialog, productId, known),
            openFolder: dialog.LaunchArchiveFolderAsync);
        model.ShowOriginals = (settings, scope, offer) => ShowOriginalApprovalsAsync(dialog, settings, scope, offer);
        model.SetLocalArchiveCheck(libraryHealth?.LastArchiveCheck, showLocalCheck);
        model.SetKnownArchiveUpdates(_knownArchiveUpdates);
        void RefreshLocalCheck() => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gogArchiveWindow, dialog))
                model.SetLocalArchiveCheck(libraryHealth?.LastArchiveCheck);
        });
        if (libraryHealth != null)
            libraryHealth.ArchiveChecked += RefreshLocalCheck;
        dialog.DataContext = model;
        dialog.Opened += (_, _) => model.LoadAssignments.Execute(null);
        void RefreshPublished() => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gogArchiveWindow, dialog))
                model.ArchivePublished();
        });
        gogDownloads.ArchivePublished += RefreshPublished;
        void RefreshCleanup(GogArchiveCleanupRun result) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_gogArchiveWindow, dialog))
                model.RefreshCleanupResults(result);
        });
        CleanupChanged += RefreshCleanup;
        var waitingForImport = false;
        dialog.Closing += async (_, closing) =>
        {
            if (waitingForImport)
            {
                closing.Cancel = true;
                return;
            }
            var pending = model.CancelImportWorkForClose();
            if (pending.Length == 0 && !model.HasOriginalOffer)
                return;
            closing.Cancel = true;
            waitingForImport = true;
            try
            {
                await Task.WhenAll(pending);
                await model.FinishOriginalImportAsync();
            }
            finally
            {
                waitingForImport = false;
                Dispatcher.UIThread.Post(dialog.Close);
            }
        };
        _gogArchiveWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            gogDownloads.ArchivePublished -= RefreshPublished;
            if (libraryHealth != null)
                libraryHealth.ArchiveChecked -= RefreshLocalCheck;
            CleanupChanged -= RefreshCleanup;
            model.Dispose();
            _gogArchiveWindow = null;
        };
        dialog.Show(owner);
    }

    internal async Task ShowOriginalApprovalsAsync(Window owner, DownloadSettings settings,
        IReadOnlySet<GogOriginalKey>? scope = null, bool offer = true)
    {
        if (gogArchive == null || workspace.Settings.Downloads != settings) return;
        var model = new GogOriginalApprovalsViewModel(_cleanupArchive, settings, scope, offer, async (id, ct) =>
        {
            var variants = await gogArchive.ReadOriginalVariantsAsync(id, ct);
            return workspace.Settings.Downloads == settings ? variants : [];
        });
        try
        {
            await model.ReloadAsync();
            if ((!offer || model.Rows.Count > 0) && owner.IsVisible && workspace.Settings.Downloads == settings)
                await new GogOriginalApprovalsView { DataContext = model }.ShowDialog(owner);
        }
        catch (Exception ex) when (GogOriginalApprovalsViewModel.IsReadError(ex))
        {
            if (owner.IsVisible) await DesktopDialogs.ShowInfoAsync(owner, GogArchiveStrings.OriginalError);
        }
        finally
        {
            if (_gogArchiveWindow is { DataContext: GogArchiveInventoryViewModel archive } window && window != owner)
                archive.ArchiveMetadataChanged();
        }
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
