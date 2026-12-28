using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    internal DownloadManagerService? DirectArchiveManager { get; set; }

    internal bool HasPendingDirectArchive(MediaItem? item) => item != null &&
        GogMediaItemStateHelper.TryGetGameId(item) is { } product &&
        DirectArchiveManager?.PendingDirectArchives(item.Id).Any(release => release.Direct!.BaseProduct == product) == true;

    internal bool CanRetryDirectArchive(MediaItem? item) => !IsLaunchInProgress &&
        !IsAdditionalInstallerReserved(item) && HasPendingDirectArchive(item);

    internal async Task RetryDirectArchiveAsync(MediaItem? item, CancellationToken ct)
    {
        if (item == null || CurrentWindow is not { } owner || !CanRetryDirectArchive(item)) return;
        var log = new ProcessLogViewModel(T("Gog.Archive.RetryTitle", "Retry archiving") + " · " + item.Title);
        var dialog = new ProcessLogView { DataContext = log };
        dialog.Show(owner);
        log.EnableCancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, log.Token);
        try { await RetryDirectArchivesAsync(item, dialog, cancellation.Token, log); }
        finally
        {
            log.MarkFinished();
            log.IsRunning = false;
            AttachDirectArchiveRetry(item, dialog, log);
        }
    }

    private void AttachDirectArchiveRetry(MediaItem item, Window owner, ProcessLogViewModel log)
    {
        if (!owner.IsVisible || !HasPendingDirectArchive(item))
            return;
        log.RetryArchiveCommand = new AsyncRelayCommand(async ct =>
        {
            if (!log.BeginRetry()) return;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, log.Token);
            try { await RetryDirectArchivesAsync(item, owner, cancellation.Token, log); }
            finally
            {
                log.MarkFinished();
                log.IsRunning = false;
                if (!HasPendingDirectArchive(item))
                    log.RetryArchiveCommand = null;
            }
        });
    }

    private async Task RetryDirectArchivesAsync(MediaItem item, Window owner, CancellationToken ct, ProcessLogViewModel log)
    {
        if (DirectArchiveManager is not { } manager || !CanRetryDirectArchive(item))
            return;
        if (Workspace.Settings.Downloads.GameArchiveDisabled)
        {
            AppendProcessLog(log, GogArchiveVolume.Message(DownloadReason.GameArchiveDisabled));
            return;
        }
        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return;
        using var foreground = TrackForegroundOperation();
        var messages = new List<string>();
        foreach (var release in manager.PendingDirectArchives(item.Id))
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var direct = release.Direct!;
                var installed = StoreInstallationReceipt.Read(item);
                var dlc = direct.IsDlc ? ReadInstalledDlcs(item).SingleOrDefault(state => state.ProductId == release.GameId) : null;
                var applied = direct.IsDlc && dlc != null ? StoreInstallationReceipt.ReadDlc(item, dlc) : installed;
                if (Workspace.FindParentNode(item) == null || installed is not { Store: DownloadStore.Gog, Receipt: { } baseReceipt } ||
                    installed.StoreGameId != direct.BaseProduct || installed.Platform != release.Platform ||
                    baseReceipt.PathHash != direct.Installation.PathHash || applied?.StoreGameId != release.GameId ||
                    !item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallPath, out var stored) ||
                    !GogInstallPathHelper.TryResolveStoredPath(stored, out var root) ||
                    await FindSharedInstallGamesAsync(root, item) is not { Count: 0 })
                    throw GogStagingEvidence.Protected();

                var libraryVersion = Workspace.GetLibraryVersion?.Invoke();
                var exactInstall = direct.Matches(applied, release);
                var version = exactInstall ? direct.IsDlc ? dlc?.InstalledVersion :
                    item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion) : null;
                var language = exactInstall ? item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage) : null;
                var title = dlc?.Title ?? item.Title;
                AppendProcessLog(log, title + " · " + T("Gog.Archive.RetryChecking", "Checking the retained installer…"));
                var baseTitle = item.Title;
                var success = await Task.Run(() => manager.RetryDirectGogArchiveAsync(release, (pending, settings, current) =>
                    _gogInstallerWorkflowService.RetryDirectArchiveAsync(pending, settings, title, baseTitle, version, language,
                        () => current() && Workspace.GetLibraryVersion?.Invoke() == libraryVersion,
                        folder => UiThreadHelper.InvokeAsync(() => DesktopDialogs.ShowConfirmAsync(owner,
                            string.Format(T("Gog.Archive.NewFolderRetryFormat",
                                "The archive folder for this game is occupied. Create a new folder instead?\n{0}\nYou can also assign an existing installer in the game archive and retry later."), folder),
                            preferCancel: true, confirmLabel: T("Gog.Archive.CreateRetryFolder", "Create archive folder"),
                            cancelLabel: T("Gog.Archive.RetryLater", "Archive later"))).Unwrap(), ct), ct), ct);
                messages.Add(title + " · " + (success
                    ? T("Gog.Archive.RetrySucceeded", "The retained installer was archived.")
                    : GogArchiveVolume.Message(DownloadReason.GogArchiveStagingProtected)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                messages.Add(T("Gog.Archive.RetryCancelled", "Archiving cancelled. Retained installer files are kept."));
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or ArgumentException)
            {
                var reason = GogArchivePublication.FailureReason(ex);
                var detail = reason == DownloadReason.ArchiveBusy && manager.PendingDirectArchiveBlocker(item.Id) is { } blocker
                    ? string.Format(T("Gog.Archive.RetryBlockedJob", "Download Manager order for {0} ({1}, {2}) is still using this installation. Finish or cancel that order in the Download Manager, then retry archiving."),
                        item.Title, T("Downloads.State." + blocker.State, blocker.State.ToString()), blocker.Id.ToString("N")[..8])
                    : GogArchiveVolume.Message(reason);
                messages.Add((release.Direct!.IsDlc ? release.ProductTitle ?? release.GameId : item.Title) + " · " +
                    string.Format(T("Gog.Archive.RetryFailedFormat", "The retained installer could not be archived. {0}"),
                    detail) + Environment.NewLine + release.Path);
            }
        }
        item.NotifyStorePresentationChanged();
        foreach (var message in messages) AppendProcessLog(log, message);
    }

    private static string ArchiveCompletionMessage(GogInstallerWorkflowResult result) =>
        string.Format(T("Gog.Archive.PendingDetailFormat", "Archiving is pending. {0}\nInstaller files retained in: {1}"),
            GogArchiveVolume.Message(result.ArchiveFailure), result.DownloadedPackage?.StagingDirectory);
}
