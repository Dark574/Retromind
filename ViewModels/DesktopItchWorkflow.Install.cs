using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopItchWorkflow
{
    internal static string? GameId(MediaItem? item) =>
        item != null && StoreGameIdentityHelper.TryGetIdentity(item, out var store, out var game) &&
        store == StoreProviderIds.Itch && long.TryParse(game, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? game : null;

    internal static bool ShouldOfferInstall(MediaItem? item) => GameId(item) != null &&
        string.IsNullOrEmpty(item!.GetPrimaryLaunchPath()) &&
        !item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallationReceipt);

    internal async Task QueueInstallAsync(MediaItem item, Window owner, bool fromPlay = false)
    {
        if (provider == null || !ItchButler.IsAvailable || !ShouldOfferInstall(item) || Workspace.FindParentNode(item) == null)
            return;
        using var operation = fromPlay ? TrackForegroundOperation() : TryBeginStoreOperation();
        if (operation == null)
            return;
        var id = GameId(item)!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var revision = provider.AccountRevision;
            ItchPackageList packages;
            using (BeginBusyCursor(owner))
                packages = await provider.GetPackagesAsync(long.Parse(id, CultureInfo.InvariantCulture), timeout.Token);

            if (packages.Uploads.Length == 0)
            {
                var message = packages.RequiresClaim
                    ? T("Itch.Install.ClaimOnSite", "Claim this bundle game on itch.io before installing it.")
                    : T("Itch.Install.NoPackage", "No downloadable package is available to this account.");
                if (packages.StorePage is { } page && await ShowConfirmDialog(owner,
                        $"{message}\n\n{T("Itch.Picker.OpenPage", "Open on itch.io")}?"))
                    await SystemBrowserLauncher.TryOpenQuietlyAsync(page, CancellationToken.None);
                else if (packages.StorePage == null)
                    await ShowInfoDialog(owner, message);
                return;
            }

            var choices = UploadChoices(packages).ToArray();
            var linux = choices.Where(choice => choice.Available && choice.Value.Platform == "linux").ToArray();
            var available = choices.Where(choice => choice.Available).ToArray();
            var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Install.ChoosePackage", "Select an itch.io package"),
                choices, T("Itch.Install.Enqueue", "Queue installation"), linux.Length == 1 ? linux[0] :
                    available.Length == 1 ? available[0] : null);
            if (selected == null)
                return;

            var package = selected.Value;
            string? runnerId = null;
            if (package.Platform == "windows")
            {
                var runner = await ChooseRunnerAsync(owner, item);
                if (runner == null)
                    return;
                runnerId = runner.Value;
            }

            if (revision != provider.AccountRevision || Workspace.FindParentNode(item) == null || GameId(item) != id ||
                !ShouldOfferInstall(item))
                throw new ItchException(ItchFailure.AccountChanged);
            var plan = await Task.Run(() => ItchDownloadPlan.Create(AppPaths.DataRoot, package, runnerId));
            if (!downloads.Enqueue(item.Id, DownloadStore.Itch, DownloadKind.Installation, platform: package.Platform,
                    storeGameId: id, itch: plan))
                await ShowInfoDialog(owner, T("Itch.Install.QueueUnavailable", "The installation could not be queued. Check the Download Manager for an existing order."));
        }
        catch (ItchException exception)
        {
            await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(exception.Failure));
        }
        catch (OperationCanceledException)
        {
            await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(ItchFailure.Offline));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(ItchFailure.TargetUnavailable));
        }
    }

    internal static IEnumerable<ItchChoiceDialog.Choice<ItchPackageSelection>> UploadChoices(ItchPackageList packages)
    {
        return packages.Uploads.SelectMany(ChoicesForUpload)
            .OrderBy(choice => choice.Available ? choice.Value.Platform == "linux" ? 0 : 1 : 2)
            .ThenByDescending(choice => choice.Value.Upload.VersionOrder)
            .ThenBy(choice => choice.Value.Upload.Prerelease)
            .ThenByDescending(choice => choice.Value.Upload.CreatedAt)
            .ThenBy(choice => choice.Value.Upload.Label, MediaSortHelper.NaturalStringComparer);

        IEnumerable<ItchChoiceDialog.Choice<ItchPackageSelection>> ChoicesForUpload(ItchUpload upload)
        {
            var platforms = new List<(string Id, string Label)>(2);
            if (upload.Linux) platforms.Add(("linux", "Linux"));
            if (upload.Windows) platforms.Add(("windows", "Windows"));
            if (platforms.Count == 0)
                platforms.Add(("", string.Join(", ", new[] { upload.Mac ? "macOS" : "", upload.Android ? "Android" : "" }
                    .Where(value => value.Length > 0))));
            foreach (var (platform, platformLabel) in platforms)
            {
                var label = string.Join(" · ", new[]
                {
                    upload.Label ?? $"#{upload.Id}", platformLabel,
                    upload.Size > 0 ? StoreDiskSpaceHelper.FormatByteSize(upload.Size) : "", upload.Version ?? "",
                    UploadStatusText(upload)
                }.Where(value => value.Length > 0));
                yield return new ItchChoiceDialog.Choice<ItchPackageSelection>(
                    new(packages.AccountId, packages.Session, upload, platform), label, upload.Supported);
            }
        }
    }

    private static string UploadStatusText(ItchUpload upload) => upload.Status switch
    {
        ItchUploadStatus.Ready => "",
        ItchUploadStatus.External when upload.Host is { } host => string.Format(CultureInfo.CurrentCulture,
            T("Itch.Install.ExternalHost", "External download via {0}"), host),
        ItchUploadStatus.External => T("Itch.Install.External", "External download"),
        ItchUploadStatus.UnknownStorage => T("Itch.Install.UnknownStorage", "Unsupported download source"),
        ItchUploadStatus.MissingBuild => T("Itch.Install.MissingBuild", "Wharf build ID is missing"),
        ItchUploadStatus.InconsistentBuild => T("Itch.Install.InconsistentBuild", "The build does not match the upload"),
        ItchUploadStatus.BuildUnavailable => T("Itch.Install.BuildUnavailable", "Full Wharf archive unavailable"),
        ItchUploadStatus.Demo => T("Itch.Install.Demo", "Demo"),
        ItchUploadStatus.Extra => T("Itch.Install.Extra", "Extra file"),
        ItchUploadStatus.Preorder => T("Itch.Install.Preorder", "Preorder placeholder"),
        ItchUploadStatus.UnsupportedPlatform => T("Itch.Install.UnsupportedPlatform", "No Linux or Windows package"),
        ItchUploadStatus.UnsupportedFormat => T("Itch.Install.UnsupportedFormat", "Unsupported archive format. Use ZIP, TAR, TAR.GZ, TAR.BZ2, TAR.XZ, 7z or RAR."),
        ItchUploadStatus.ArchiveReaderUnavailable => T("Itch.Install.ArchiveReaderUnavailable", "The archive reader is unavailable"),
        ItchUploadStatus.Unavailable => T("Itch.Install.UploadUnavailable", "Download unavailable to this account"),
        _ => T("Itch.Install.FormatUnverified", "Archive format could not be verified")
    };

    private async Task<ItchChoiceDialog.Choice<string?>?> ChooseRunnerAsync(Window owner, MediaItem item)
    {
        var choices = Workspace.Settings.RunnerVersions.Where(runner => ResolveRunner(runner) != null)
            .Select(runner => new ItchChoiceDialog.Choice<string?>(runner.Id, runner.Name)).ToList();
        if (EnvironmentPathHelper.TryFindExecutableInCurrentPath("wine") != null)
            choices.Add(new ItchChoiceDialog.Choice<string?>(null, T("Itch.Install.SystemWine", "System Wine")));
        if (choices.Count == 0)
        {
            await ShowInfoDialog(owner, T("Itch.Install.NoRunner", "Configure a Wine or Proton runner before installing a Windows package."));
            return null;
        }
        var preferred = item.RunnerVersionId ?? Workspace.FindInheritedEmulator(item)?.DefaultRunnerVersionId;
        return await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Install.ChooseRunner", "Select a Windows runner"), choices,
            T("Itch.Install.Enqueue", "Queue installation"), choices.FirstOrDefault(choice => choice.Value == preferred) ??
            (choices.Count == 1 ? choices[0] : null));
    }

    private static string? ResolveRunner(RunnerVersionConfig runner)
    {
        var executable = RunnerVersionPathHelper.ResolveExecutablePath(runner.Kind, runner.Path);
        if (executable == null || !File.Exists(executable))
            return null;
        return runner.Kind == RunnerVersionKind.Proton
            ? EnvironmentPathHelper.TryFindExecutableInCurrentPath("umu-run") == null ? null : "umu-run"
            : StoreInstallPathHelper.ToStoredPath(executable, preferPortablePath: true);
    }

    internal async Task<DownloadOutcome> ExecuteInstallAsync(MediaItem item, DownloadExecution execution, CancellationToken ct)
    {
        if (GameId(item) != execution.Job.StoreGameId || execution.Job.Itch == null)
            return new DownloadOutcome(DownloadState.Failed, DownloadReason.GameUnavailable);

        var operation = new ItchInstallation(AppPaths.DataRoot, execution.Job);
        try
        {
            var root = await Task.Run(operation.Target, ct);
            var receipt = await Task.Run(() => operation.Recover(root), ct);
            if (receipt == null && !ShouldOfferInstall(item))
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.UnsafeDirectory);

            var runner = execution.Job.Platform == "windows"
                ? execution.Job.Itch.RunnerId is { } id
                    ? Workspace.Settings.RunnerVersions.FirstOrDefault(config => config.Id == id)
                    : null
                : null;
            var launcher = execution.Job.Platform == "windows"
                ? runner != null ? ResolveRunner(runner) :
                  execution.Job.Itch.RunnerId == null && EnvironmentPathHelper.TryFindExecutableInCurrentPath("wine") != null
                    ? "wine" : null
                : null;
            if (execution.Job.Platform == "windows" && launcher == null)
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.ItchRunnerUnavailable);

            if (receipt == null)
            {
                var result = await PrepareAndPublishAsync(operation, root, execution, ct);
                if (result.Deferred)
                    return new DownloadOutcome(DownloadState.Queued);
                receipt = result.Receipt;
            }
            else if (!execution.BeginInstallation())
                return new DownloadOutcome(DownloadState.Queued);

            if (receipt == null)
                return new DownloadOutcome(DownloadState.Paused, DownloadReason.ItchLaunchChoice);
            if (Workspace.FindParentNode(item) is not { } node || GameId(item) != receipt.Game)
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.GameUnavailable);

            var alreadyApplied = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallationReceipt) == receipt.Job.ToString("N") &&
                                 item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) == operation.RelativePath;
            if (!alreadyApplied)
            {
                if (!ShouldOfferInstall(item))
                    return new DownloadOutcome(DownloadState.Failed, DownloadReason.UnsafeDirectory);
                ApplyInstallation(item, operation, receipt, launcher, runner);
            }

            var installed = new InstalledGameVersion(item.Id, DownloadStore.Itch, receipt.Game, receipt.Sha256, receipt.Platform);
            var saved = await SaveInstalledGameAsync(item, installed,
                release: () => _ = Task.Run(() => ReleasePackage(operation)), installationToken: receipt.Job);
            await RefreshItemPresentationAsync(node);
            NotifyPlayAvailabilityChanged();
            return new DownloadOutcome(DownloadState.Completed, saved ? DownloadReason.None : DownloadReason.SavePending,
                Installation: installed with { Receipt = StoreInstallationReceipt.Read(item)?.Receipt });
        }
        catch (ItchException exception)
        {
            return exception.Failure switch
            {
                ItchFailure.AccountChanged or ItchFailure.SignedOut => new(DownloadState.Failed, DownloadReason.ItchAccountChanged),
                ItchFailure.InvalidCredentials or ItchFailure.ApiKeyRejected => new(DownloadState.Failed, DownloadReason.SignIn),
                ItchFailure.Forbidden or ItchFailure.DownloadDenied => new(DownloadState.Failed, DownloadReason.ItchDownloadDenied),
                ItchFailure.Offline => new(DownloadState.Failed, DownloadReason.NetworkFailure),
                ItchFailure.TargetUnavailable => new(DownloadState.WaitingForSpace, DownloadReason.ItchTargetUnavailable),
                ItchFailure.InsufficientSpace => new(DownloadState.WaitingForSpace, DownloadReason.InstallationSpace),
                ItchFailure.InvalidPackage => new(DownloadState.Failed, DownloadReason.ItchInvalidPackage),
                ItchFailure.TargetOccupied => new(DownloadState.Failed, DownloadReason.UnsafeDirectory),
                _ => new(DownloadState.Failed, DownloadReason.OperationFailed)
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new DownloadOutcome(DownloadState.Failed, DownloadReason.ItchTargetUnavailable);
        }
    }

    private async Task<(ItchInstallReceipt? Receipt, bool Deferred)> PrepareAndPublishAsync(ItchInstallation operation,
        StoreDirectoryDeletionHelper.DirectoryIdentity root, DownloadExecution execution, CancellationToken ct)
    {
        var work = await Task.Run(() => operation.OpenWork(root), ct);
        var package = await Task.Run(() => ItchInstallation.ReadPackage(work), ct);
        if (provider == null)
            throw new ItchException(ItchFailure.Unavailable);
        if (package == null)
        {
            package = await provider.WithDownloadCredentialAsync(operation.GameId, operation.Plan, execution.Job.Platform!,
                (key, downloadKey, token) => ItchPackageTransfer.Shared.DownloadAsync(work, operation.Plan, downloadKey, key,
                    execution.Settings.BytesPerSecond, execution.Progress, token, reason =>
                    {
                        try
                        {
                            errors.Report(new ErrorReport("Itch.DownloadRestarted", ErrorSeverity.Diagnostic,
                                nameof(ItchPackageTransfer), $"The itch.io download restarted from byte zero. {reason}",
                                CorrelationId: execution.Job.Id.ToString("N")));
                        }
                        catch { /* Diagnostics must not interrupt a download. */ }
                    }), ct);
        }
        if (!await provider.IsDownloadSessionCurrentAsync(operation.Plan, ct))
            throw new ItchException(ItchFailure.AccountChanged);
        ct.ThrowIfCancellationRequested();
        if (!execution.BeginInstallation())
            return (null, true);

        StoreDirectoryDeletionHelper.DirectoryIdentity candidate;
        try
        {
            candidate = await Task.Run(() => operation.ExtractAsync(root, work, package, CancellationToken.None));
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException ||
                                          exception is ItchException { Failure: ItchFailure.InvalidPackage })
        {
            await Task.Run(() => operation.DiscardPackage(work));
            throw new ItchException(ItchFailure.InvalidPackage);
        }

        try
        {
            var platform = execution.Job.Platform!;
            var targets = await Task.Run(() => ItchLaunchTarget.Find(candidate, platform));
            var target = targets.Count switch
            {
                0 => throw new ItchException(ItchFailure.InvalidPackage),
                1 => targets[0],
                _ when CurrentWindow is { IsVisible: true } owner => (await ItchChoiceDialog.ChooseAsync(owner,
                    T("Itch.Install.ChooseExecutable", "Select the game executable"),
                    targets.Select(target => new ItchChoiceDialog.Choice<ItchLaunchTarget>(target, target.Path)).ToArray(),
                    T("Itch.Install.ConfirmExecutable", "Use this executable")))?.Value,
                _ => null
            };
            if (target == null)
                return (null, false);

            return (await Task.Run(() => operation.Publish(root, candidate, package, target)), false);
        }
        finally
        {
            await Task.Run(() => operation.DiscardCandidate(root, work));
        }
    }

    private static void ApplyInstallation(MediaItem item, ItchInstallation operation, ItchInstallReceipt receipt,
        string? launcher, RunnerVersionConfig? runner)
    {
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = operation.RelativePath;
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = receipt.Platform;
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = receipt.Sha256;
        item.Files = [new MediaFileRef { Kind = MediaFileKind.LibraryRelative, Index = 1, Path = $"{operation.RelativePath}/{receipt.Launch.Path}" }];
        item.WorkingDirectory = string.IsNullOrEmpty(receipt.Launch.Directory)
            ? operation.RelativePath : $"{operation.RelativePath}/{receipt.Launch.Directory}";
        item.MediaType = receipt.Platform == "linux" ? MediaType.Native : MediaType.Emulator;
        item.EmulatorId = null;
        item.LauncherPath = launcher;
        var arguments = string.Join(" ", receipt.Launch.Arguments.Select(GogPlayTaskParser.QuoteArgumentIfNeeded));
        item.LauncherArgs = launcher == null ? arguments : ("{file} " + arguments).TrimEnd();
        item.RunnerVersionId = runner?.Id;
        if (launcher != null && string.IsNullOrWhiteSpace(item.PrefixPath))
            item.PrefixPath = Path.Combine("Prefixes", $"itchio_{operation.GameId}");
    }

    private static void ReleasePackage(ItchInstallation operation)
    {
        try { operation.ReleaseAfterLibrarySave(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ItchException)
        {
            // The installed proof is durable. A missing or changed volume must not send cleanup elsewhere.
        }
    }
}
