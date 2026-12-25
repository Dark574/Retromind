using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopItchWorkflow
{
    internal static bool CanReplace(MediaItem? item) =>
        item != null && ItchUpdateTarget.Capture(item) != null && !IsUninstallPending(item);

    internal async Task<bool> QueueReplacementAsync(MediaItem item, Window owner, CancellationToken ct = default)
    {
        using var operation = TryBeginStoreOperation();
        return operation != null && await QueueReplacementCoreAsync(item, owner, ct);
    }

    private async Task<bool> QueueReplacementCoreAsync(MediaItem item, Window owner, CancellationToken ct,
        ItchArchiveStore.Entry? archived = null)
    {
        if (!CanReplace(item) || ItchUpdateTarget.Capture(item) is not { } target || Workspace.FindParentNode(item) == null)
            return false;
        var dataRoot = AppPaths.DataRoot;
        if (!StoreInstallPathHelper.TryResolveStoredPath(target.StoredPath, out var path, dataRoot) ||
            await Task.Run(() => target.ReadReceipt(dataRoot), ct) is not { } previous)
        {
            await ShowInfoDialog(owner, T("Itch.Replace.MissingReceipt", "The existing installation receipt or drive is unavailable."));
            return false;
        }

        try
        {
            var directory = await Task.Run(() => StoreDirectoryDeletionHelper.CaptureDirectory(path), ct);
            var accountRevision = provider?.AccountRevision;
            if (archived == null)
            {
                var source = await ChooseArchivedSourceAsync(owner, target.Installation.StoreGameId, entry => CanReplaceFromArchive(previous, entry.Receipt, entry.Association.GameId), GameId(item) != null, allowLocalReplacement: true,
                    preferred: entries => ItchUpdateResult.PreferredArchivedUpdate(previous, entries));
                if (!source.Proceed)
                    return false;
                archived = source.Entry;
            }
            if (archived != null && !CanReplaceFromArchive(previous, archived.Receipt, archived.Association.GameId))
            {
                await ShowInfoDialog(owner, T("Itch.Archive.Incompatible", "This archived package belongs to a different platform or release channel."));
                return false;
            }
            ItchPackageList? packages = null;
            if (archived == null && provider != null && GameId(item) != null && target.GameId is { } providerId)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(35));
                try
                {
                    using (BeginBusyCursor(owner))
                        packages = await provider.GetPackagesAsync(providerId, timeout.Token, previous);
                }
                catch (ItchException exception)
                {
                    await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(exception.Failure));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(ItchFailure.Offline));
                }
            }
            ct.ThrowIfCancellationRequested();

            ItchChoiceDialog.Choice<ItchPackageSelection>[] choices = archived != null
                ? [new(archived.Selection, ArchiveEntryText(archived), archived.Available)]
                : packages == null ? [] : UploadChoices(packages).Where(choice => choice.Value.Platform == previous.Platform &&
                    (choice.Value.Upload.CanUseLocalPackage || choice.Value.Upload.CanProbeExternal)).ToArray();
            var manualUpload = ManualUpload(previous.Platform, ItchUploadStatus.FormatUnverified, previous.Upload, previous.Build,
                T("Itch.Replace.LocalForInstalled", "Local archive for the installed version"), previous.InstalledUpload?.Channel);
            if (archived == null)
                choices = [.. choices, new(ManualReplacementSelection(previous, packages, manualUpload),
                    manualUpload.DisplayName!)];
            var published = packages?.Uploads.FirstOrDefault(upload => upload.Id == previous.Upload);
            var initial = archived != null ? choices[0] : choices.FirstOrDefault(choice => published != null && choice.Value.Upload.Id == published.Id &&
                choice.Value.Upload.BuildId == published.BuildId && choice.Value.Upload.Supported) ?? choices.LastOrDefault();
            var hint = new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var details = new StackPanel { Spacing = 5, Children = { hint, error } };
            if (packages?.HistoryUnavailable == true)
                error.Text = T("Itch.Replace.HistoryUnavailable", "Build history is unavailable. You can still use the published build or a local archive.");

            ItchLocalPackageSource? local = null;
            var external = false;
            var selected = await ItchChoiceDialog.ChooseAsync(owner,
                T("Itch.Replace.Title", "Update or reinstall itch.io game"), choices,
                Workspace.Settings.Downloads.DownloadManagerDisabled ? DownloadStrings.Install :
                    T("Itch.Replace.Enqueue", "Queue replacement"), initial, details,
                canConfirm: choice => choice.Upload.Supported,
                extraActions: archived == null ?
                [
                    new(T("Itch.Install.LocalPackage", "Install local package…"), choice => choice.Upload.CanUseLocalPackage,
                        async (dialog, choice) =>
                        {
                            external = false;
                            local = await ChooseLocalPackageAsync(dialog, item.Title, previous.ProductKey, choice.Value,
                                Workspace.Settings.PreferPortableLaunchPaths, message => error.Text = message);
                            return local != null;
                        }),
                    new(ExternalInstallationActionLabel, choice => choice.Upload.CanProbeExternal,
                        async (dialog, choice) =>
                        {
                            try
                            {
                                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                                external = await provider!.ProbeExternalPackageAsync(target.GameId ?? throw new ItchException(ItchFailure.DownloadDenied),
                                    BuildPlan(choice.Value, confirmedOlder: NeedsDowngradeConfirmation(choice.Value), source: null,
                                        externalDownload: true), previous.Platform, timeout.Token);
                                return external;
                            }
                            catch (ItchException exception) { error.Text = ItchIntegrationViewModel.TextFor(exception.Failure); }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            { error.Text = ItchIntegrationViewModel.TextFor(ItchFailure.Offline); }
                            return false;
                        })
                ] : null);
            ct.ThrowIfCancellationRequested();
            if (selected == null)
                return false;
            var selection = selected.Value;
            var older = NeedsDowngradeConfirmation(selection);
            if ((older || local != null || archived != null && archived.Receipt.Sha256 != previous.Sha256 &&
                archived.Receipt.BuildId == null) && !await ShowConfirmDialog(owner, older
                    ? T("Itch.Replace.ConfirmDowngrade", "This package is older or from a different classic upload. Install this version?")
                    : T("Itch.Replace.ConfirmLocalVersion", "Retromind cannot verify the version of this local archive. Install it even if it is older than the installed package?")))
                return false;
            ct.ThrowIfCancellationRequested();
            if (ItchUpdateTarget.Capture(item) != target || Workspace.FindParentNode(item) == null ||
                archived == null && local == null && accountRevision != provider?.AccountRevision)
                throw new ItchException(ItchFailure.AccountChanged);
            var plan = await Task.Run(() => BuildPlan(selection, older, local, external), ct);
            if (!plan.IsValid || !plan.ValidProduct(previous.ProductKey))
            {
                await ShowInfoDialog(owner, T("Itch.Replace.SourceInvalid", "Choose a compatible package for this installation."));
                return false;
            }
            var jobId = Guid.NewGuid();
            if (downloads.Enqueue(item.Id, DownloadStore.Itch, DownloadKind.Update, platform: previous.Platform,
                    storeGameId: previous.ProductKey, itch: plan, requestedId: jobId))
            {
                if (Workspace.Settings.Downloads.DownloadManagerDisabled)
                    DirectDownloadProgress.Show(owner, downloads, jobId, item.Title);
                return true;
            }
            await ShowInfoDialog(owner, Workspace.Settings.Downloads.DownloadManagerDisabled
                ? T("Downloads.DirectInstallUnavailable", "The installation could not start. Check the outstanding download orders.")
                : T("Itch.Install.QueueUnavailable", "The installation could not be queued. Check the Download Manager for an existing order."));
            return false;

            bool IsProvenNewer(ItchPackageSelection choice) => archived != null
                ? ItchUpdateResult.IsArchivedUpdate(previous, archived)
                : ItchUpdateResult.Compare(previous, choice.Upload).State == ItchUpdateState.Available;

            bool NeedsDowngradeConfirmation(ItchPackageSelection choice) => previous.Build is { } installed
                ? choice.Upload.BuildId != installed && !IsProvenNewer(choice) : choice.Upload.Id != previous.Upload;

            ItchDownloadPlan BuildPlan(ItchPackageSelection choice, bool confirmedOlder, ItchLocalPackageSource? source,
                bool externalDownload)
            {
                directory.Verify();
                var replacement = new ItchReplacement(previous.Job, previous.Sha256, directory.Entry.Inode,
                    previous.Upload, previous.Build, previous.InstalledUpload?.Channel, confirmedOlder, ConfirmedNewer: IsProvenNewer(choice));
                return ItchDownloadPlan.Create(dataRoot, choice, null, path, replacement: replacement,
                    storedReplacementPath: target.StoredPath) with
                    { LocalSource = source, ExternalDownload = externalDownload, ArchivedSource = archived?.Source };
            }
        }
        catch (ItchException exception)
        {
            await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(exception.Failure));
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(ItchFailure.TargetUnavailable));
            return false;
        }
    }

    internal static ItchPackageSelection ManualReplacementSelection(ItchInstallReceipt previous, ItchPackageList? packages,
        ItchUpload? manual = null) => new(previous.Upload != null ? packages?.AccountId ?? 0 : 0,
            previous.Upload != null ? packages?.Session ?? Guid.Empty : Guid.Empty,
            manual ?? ManualUpload(previous.Platform, ItchUploadStatus.FormatUnverified, previous.Upload, previous.Build,
                channel: previous.InstalledUpload?.Channel), previous.Platform);

    internal static bool CanReplaceFromArchive(ItchInstallReceipt previous, ItchArchiveReceipt archive, long? associatedGame = null) =>
        (archive.ProductKey == previous.ProductKey || archive.Origin == ItchArchiveOrigin.Manual &&
            associatedGame != null && associatedGame == ItchArchiveMetadata.ProviderId(previous.ProductKey)) && archive.Platform == previous.Platform &&
        (previous.Upload == null || (previous.Build.HasValue ? archive.UploadId == previous.Upload && archive.BuildId.HasValue : !archive.BuildId.HasValue)) &&
        (previous.InstalledUpload?.Channel is not { } channel || archive.Evidence.Offer.Channel is not { } incoming ||
         channel == incoming);

    private async Task<(ItchInstallReceipt? Receipt, DownloadReason Deferred)> ReplaceInstallationAsync(MediaItem item,
        ItchInstallation operation, StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work, ItchExtractedTree candidate,
        ItchLocalPackage package, ItchPackageFile source, DownloadExecution execution, CancellationToken ct)
    {
        var (old, previous) = await Task.Run(() => operation.OpenPrevious(root), ct);
        var retainedFiles = operation.Plan.Replacement?.RetainedFiles == true;
        var tree = await Task.Run(() => new ItchReplacementTree(old, previous, candidate, ct, retainedFiles), ct);
        var conflicts = tree.Conflicts;
        var resolution = ItchConflictResolution.KeepExisting;
        if (conflicts.Count != 0)
        {
            if (CurrentWindow is not { IsVisible: true } owner)
                return (null, DownloadReason.ItchReplacementConflict);
            var message = T("Itch.Replace.ConflictHint", "These paths contain user files or changes. Pick how to resolve these conflicts.");
            var list = new ListBox { ItemsSource = conflicts.Select(conflict => string.Join(" / ", conflict.Existing) + " → " + conflict.Incoming).ToArray(), MaxHeight = 260 };
            var choices = new ItchChoiceDialog.Choice<ItchConflictResolution>[]
            {
                new(ItchConflictResolution.KeepExisting, T("Itch.Replace.KeepExisting", "Keep my files")),
                new(ItchConflictResolution.UsePackage, T("Itch.Replace.UsePackage", "Replace the listed paths with the package files"))
            };
            var selected = await ItchChoiceDialog.ChooseAsync(owner,
                T("Itch.Replace.Conflicts", "Installation conflicts"), choices,
                T("Itch.Replace.ApplyChoice", "Apply choice"), choices[0],
                new StackPanel { Spacing = 5, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, list } });
            if (selected == null)
                return (null, DownloadReason.ItchReplacementConflict);
            resolution = selected.Value;
            if (resolution == ItchConflictResolution.UsePackage && !await ShowConfirmDialog(owner,
                T("Itch.Replace.ConfirmOverwrite", "Replace the listed files and folders, including their contents? Changes at those paths will be lost.")))
                return (null, DownloadReason.ItchReplacementConflict);
        }
        await Task.Run(() => tree.Merge(resolution, ct), ct);
        ct.ThrowIfCancellationRequested();
        var launch = retainedFiles ? null : await Task.Run(() => ValidateReplacementLaunch(item, old, candidate, previous), ct);
        if (launch == null)
            launch = await PickLaunchTargetAsync(operation, candidate, package, browserOnly: previous.Launch.Browser);
        if (launch == null)
            return (null, DownloadReason.ItchLaunchChoice);
        using var guard = TryBeginStoreOperation();
        if (guard == null || downloads.IsPlaying(item.Id) || await Task.Run(() => ItchInstallation.IsInUse(old.Path), ct))
            return (null, DownloadReason.GameActive);
        if (Workspace.FindParentNode(item) == null || !MatchesPreviousItem(item, operation))
            throw new ItchException(ItchFailure.TargetOccupied);
        var shared = await FindSharedInstallGamesAsync(old.Path, item);
        if (shared is not { Count: 0 })
            return (null, DownloadReason.ItchSharedDirectory);
        ct.ThrowIfCancellationRequested();
        if (Workspace.FindParentNode(item) == null || !MatchesPreviousItem(item, operation))
            throw new ItchException(ItchFailure.TargetOccupied);
        if (!execution.BeginInstallation())
            return (null, DownloadReason.GameActive);
        return (await Task.Run(() => operation.PublishReplacement(root, work, candidate, tree, package, launch, source)), DownloadReason.None);
    }

    private static bool MatchesPreviousItem(MediaItem item, ItchInstallation operation) =>
        operation.Plan.Replacement?.RetainedFiles == true
            ? ShouldOfferInstall(item) && HasRetainedConfiguration(item, operation.Platform) &&
              item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchRetainedReceipt) ==
                  operation.Plan.Replacement.PreviousJob.ToString("N") &&
              item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchRetainedRevision) ==
                  operation.Plan.Replacement.PreviousSha256 &&
              item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchRetainedPath) == operation.StoredPath
            : !IsUninstallPending(item) && ItchUpdateTarget.Capture(item) is { } actual && actual.StoredPath == operation.StoredPath &&
        actual.Installation.Platform == operation.Platform && actual.Installation.StoreGameId == operation.ProductKey &&
        actual.Installation.Receipt?.Token == operation.Plan.Replacement?.PreviousJob.ToString("N") &&
        actual.Installation.Revision == operation.Plan.Replacement?.PreviousSha256;

    internal static ItchLaunchTarget? ValidateReplacementLaunch(MediaItem item,
        StoreDirectoryDeletionHelper.DirectoryIdentity old, ItchExtractedTree candidate, ItchInstallReceipt previous)
    {
        var launch = previous.Launch;
        var configuredFile = item.GetPrimaryLaunchPath();
        if (StoreInstallPathHelper.TryResolveStoredPath(configuredFile, out var full) && StoreMutationSafety.Contains(old.Path, full))
            launch = launch with { Path = Path.GetRelativePath(old.Path, full) };
        if (StoreInstallPathHelper.TryResolveStoredPath(item.WorkingDirectory, out var working) && StoreMutationSafety.Contains(old.Path, working))
            launch = launch with { Directory = Path.GetRelativePath(old.Path, working) is "." ? "" : Path.GetRelativePath(old.Path, working) };
        if (!ItchLaunchTarget.IsSafe(launch, candidate.Directory, previous.Platform))
        {
            if (previous.Launch.Browser) return null;
            throw new ItchException(ItchFailure.ItchLaunchChanged);
        }
        return launch;
    }

    internal static void ApplyReplacementReceipt(MediaItem item, ItchInstallReceipt receipt)
    {
        var fields = new System.Collections.Generic.Dictionary<string, string>(item.CustomFields, item.CustomFields.Comparer)
        {
            [CustomFieldKeyHelper.StoreInstalledVersion] = receipt.Sha256
        };
        if (receipt.PackageOrigin == ItchPackageOrigin.Provider)
            fields.Remove(CustomFieldKeyHelper.StoreItchPackageOrigin);
        else
            fields[CustomFieldKeyHelper.StoreItchPackageOrigin] = receipt.PackageOrigin.ToString();
        if (receipt.Launch.Browser) fields[CustomFieldKeyHelper.StoreItchBrowserLaunch] = "1";
        else fields.Remove(CustomFieldKeyHelper.StoreItchBrowserLaunch);
        fields.Remove(CustomFieldKeyHelper.StoreItchVersionOverride);
        if (receipt.ArchiveGeneration is { } generation)
            fields[CustomFieldKeyHelper.StoreItchArchiveVersionGeneration] = generation.ToString("N");
        else
            fields.Remove(CustomFieldKeyHelper.StoreItchArchiveVersionGeneration);
        if (receipt.DisplayVersion == null) fields.Remove(CustomFieldKeyHelper.StoreItchDisplayVersion);
        else fields[CustomFieldKeyHelper.StoreItchDisplayVersion] = receipt.DisplayVersion;
        if (receipt.ProviderVersion == null) fields.Remove(CustomFieldKeyHelper.StoreItchProviderVersion);
        else fields[CustomFieldKeyHelper.StoreItchProviderVersion] = receipt.ProviderVersion;
        if (receipt.Build == null) fields.Remove(CustomFieldKeyHelper.StoreItchBuild);
        else fields[CustomFieldKeyHelper.StoreItchBuild] = receipt.Build.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        fields.Remove(CustomFieldKeyHelper.StoreItchRetainedReceipt);
        fields.Remove(CustomFieldKeyHelper.StoreItchRetainedPath);
        fields.Remove(CustomFieldKeyHelper.StoreItchRetainedRevision);
        CustomFieldKeyHelper.ClearItchUpdateFields(fields);
        item.CustomFields = fields;
    }
}
