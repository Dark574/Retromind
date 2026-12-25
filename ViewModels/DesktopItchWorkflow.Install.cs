using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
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

    internal static string? ProductKey(MediaItem? item) => item != null &&
        StoreProviderBadgeHelper.GetProviderId(item) == StoreProviderIds.Itch &&
        item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchArchiveProduct) is { } product &&
        ItchArchiveMetadata.IsProductKey(product) ? product : GameId(item);

    internal static bool ShouldOfferInstall(MediaItem? item) => ProductKey(item) != null &&
        !item!.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallationReceipt) &&
        (item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreItchRetainedReceipt) ||
            string.IsNullOrEmpty(item.GetPrimaryLaunchPath()));

    internal async Task QueueInstallAsync(MediaItem item, Window owner, bool fromPlay = false)
    {
        if (!ShouldOfferInstall(item) || Workspace.FindParentNode(item) == null)
            return;
        using var operation = fromPlay ? TrackForegroundOperation() : TryBeginStoreOperation();
        if (operation != null)
            await QueueInstallCoreAsync(item, owner);
    }

    private async Task<bool> QueueInstallCoreAsync(MediaItem item, Window owner,
        ItchArchiveStore.Entry? archived = null, MediaNode? createIn = null)
    {
        var id = ProductKey(item)!;
        try
        {
            var revision = provider?.AccountRevision;
            if (archived == null)
            {
                var source = await ChooseArchivedSourceAsync(owner, id, allowOnline: GameId(item) != null,
                    allowLocalReplacement: ItchArchiveMetadata.IsLocalProduct(id));
                if (!source.Proceed)
                    return false;
                archived = source.Entry;
            }

            ItchChoiceDialog.Choice<ItchPackageSelection>[] choices;
            Uri? storePage = null;
            var manualOnly = false;
            if (archived != null)
                choices = [new(archived.Selection, ArchiveEntryText(archived), archived.Available)];
            else if (ItchArchiveMetadata.IsLocalProduct(id))
            {
                manualOnly = true;
                choices = ManualPackageChoices();
            }
            else
            {
                if (provider == null || !ItchButler.IsAvailable || GameId(item) == null)
                    throw new ItchException(ItchFailure.Unavailable);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                ItchPackageList packages;
                using (BeginBusyCursor(owner))
                    packages = await provider.GetPackagesAsync(long.Parse(GameId(item)!, CultureInfo.InvariantCulture), timeout.Token);
                manualOnly = !packages.Uploads.Any(upload => upload.CanTransfer || upload.CanUseLocalPackage) &&
                    !packages.RequiresClaim && packages.StorePage != null;
                if (packages.Uploads.Length == 0 && !manualOnly)
                {
                    var message = packages.RequiresClaim
                        ? T("Itch.Install.ClaimOnSite", "Claim this bundle game on itch.io before installing it.")
                        : T("Itch.Install.NoPackage", "No downloadable package is available to this account.");
                    if (packages.StorePage is { } page && await ShowConfirmDialog(owner,
                            $"{message}\n\n{T("Itch.Picker.OpenPage", "Open on itch.io")}?"))
                        await SystemBrowserLauncher.TryOpenQuietlyAsync(page, CancellationToken.None);
                    else if (packages.StorePage == null)
                        await ShowInfoDialog(owner, message);
                    return false;
                }
                choices = manualOnly ? ManualPackageChoices() : UploadChoices(packages).ToArray();
                storePage = packages.StorePage;
            }

            var hosted = choices.Where(choice => choice.Value.Upload.Supported).ToArray();
            var available = hosted.Length > 0 ? hosted : choices.Where(choice => choice.Value.Upload.CanUseLocalPackage).ToArray();
            var platform = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform) ?? "linux";
            var preferred = available.Where(choice => choice.Value.Platform == platform).ToArray();
            var (selected, destination) = await ChooseInstallationAsync(owner, item, id, storePage, choices,
                preferred.Length == 1 ? preferred[0] : available.Length == 1 ? available[0] : null, archived, manualOnly);
            if (selected == null || destination == null)
                return false;

            var package = selected.Value;
            var retainedConfiguration = HasRetainedConfiguration(item, package.Platform);
            string? runnerId = retainedConfiguration ? item.RunnerVersionId : null;
            var runnerSelected = retainedConfiguration;
            if (package.Platform == "windows" && !retainedConfiguration && destination.LocalSource == null && archived?.Receipt.Origin != ItchArchiveOrigin.Manual)
            {
                var runner = await ChooseRunnerAsync(owner, item);
                if (runner == null)
                    return false;
                runnerId = runner.Value;
                runnerSelected = true;
            }

            if (createIn != null)
            {
                if (!ReferenceEquals(createIn, ResolveImportTarget(createIn)) ||
                    EnumerateArchiveCategories(RootItems, "").SelectMany(category => category.Value.Items).Any(other => ProductKey(other) == id))
                {
                    await ShowImportTargetChangedAsync(owner);
                    return false;
                }
                await Workspace.PublishImportAsync(createIn, [item]);
                if (!await SaveData())
                    throw new ItchException(ItchFailure.Storage);
            }
            if (archived == null && !manualOnly && revision != provider?.AccountRevision ||
                Workspace.FindParentNode(item) == null || ProductKey(item) != id || !ShouldOfferInstall(item))
                throw new ItchException(ItchFailure.AccountChanged);
            var plan = destination with { RunnerId = runnerId, RunnerSelected = runnerSelected };
            var jobId = Guid.NewGuid();
            if (downloads.Enqueue(item.Id, DownloadStore.Itch, plan.JobKind, platform: package.Platform,
                    storeGameId: id, itch: plan, requestedId: jobId))
            {
                if (Workspace.Settings.Downloads.DownloadManagerDisabled)
                    DirectDownloadProgress.Show(owner, downloads, jobId, item.Title);
                return true;
            }
            await ShowInfoDialog(owner, Workspace.Settings.Downloads.DownloadManagerDisabled
                ? T("Downloads.DirectInstallUnavailable", "The installation could not start. Check the outstanding download orders.")
                : T("Itch.Install.QueueUnavailable", "The installation could not be queued. Check the Download Manager for an existing order."));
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
        return false;
    }

    internal async Task<(ItchChoiceDialog.Choice<ItchPackageSelection>? Selection, ItchDownloadPlan? Destination)>
        ChooseInstallationAsync(Window owner, MediaItem item, string gameId, Uri? storePage,
            ItchChoiceDialog.Choice<ItchPackageSelection>[] choices, ItchChoiceDialog.Choice<ItchPackageSelection>? initial,
            ItchArchiveStore.Entry? archived = null, bool manualOnly = false)
    {
        var dataRoot = AppPaths.DataRoot;
        var preferPortable = Workspace.Settings.PreferPortableLaunchPaths;
        var reserved = downloads.Snapshot().Where(row => row.Job.Itch != null && row.Job.StoreGameId != null &&
                row.Job.State is not (DownloadState.Completed or DownloadState.Cancelled or DownloadState.Failed))
            .Select(row => row.Job.Itch!.GetInstallPath(row.Job.StoreGameId!))
            .Select(path => StoreInstallPathHelper.TryResolveStoredPath(path, out var full, dataRoot) ? full : null)
            .OfType<string>().ToHashSet(FileSystemPathIdentity.Comparer);
        string Suggest(string parent) => ItchDownloadPlan.SuggestInstallPath(parent, item.Title, gameId, reserved.Contains);
        var storedRetainedPath = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchRetainedPath);
        var field = new TextBox
        {
            Text = StoreInstallPathHelper.TryResolveStoredPath(storedRetainedPath, out var retainedPath, dataRoot)
                ? retainedPath : await Task.Run(() => Suggest(Path.Combine(dataRoot, ItchDownloadPlan.RelativeRoot)))
        };
        var browse = new Button { Content = T("Itch.Install.BrowseDestination", "Choose parent folder…") };
        var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var manualLaunch = new CheckBox { Content = T("Itch.Install.ManualLaunch", "Choose the start program manually during installation") };
        var details = new StackPanel
        {
            Spacing = 5,
            Children = { new TextBlock { Text = T("Itch.Install.Destination", "Installation path") }, field, browse, manualLaunch, error }
        };
        var alsoArchive = new CheckBox { Content = T("Itch.Archive.AlsoArchive", "Also save the package in the itch.io archive") };
        var archivePath = new TextBlock { Text = Workspace.Settings.Downloads.EffectiveItchArchiveDirectory ??
            T("Itch.Archive.ChooseInDownloads", "Choose an itch.io archive folder in the Download Manager first."),
            TextWrapping = TextWrapping.Wrap };
        alsoArchive.IsEnabled = !Workspace.Settings.Downloads.GameArchiveDisabled && Workspace.Settings.Downloads.ItchArchiveIdentity != null;
        alsoArchive.IsVisible = archivePath.IsVisible = archived == null && !Workspace.Settings.Downloads.GameArchiveDisabled;
        details.Children.Insert(4, alsoArchive);
        details.Children.Insert(5, archivePath);
        var version = new TextBox { MaxLength = 200, PlaceholderText = T("Itch.Archive.ImportVersion", "Version (optional)") };
        if (manualOnly)
        {
            details.Children.Insert(0, new TextBlock
            {
                Text = storePage == null
                    ? T("Itch.Install.ManualLocalInstructions", "Select a local game package and check its platform and installation folder.")
                    : T("Itch.Install.ManualDownloadInstructions", "No direct download is available for this game. Download it on itch.io and select the downloaded package."),
                TextWrapping = TextWrapping.Wrap
            });
            details.Children.Insert(1, version);
        }
        StoreDirectoryDeletionHelper.DirectoryIdentity? pickedParent = null;
        ItchDownloadPlan? destination = null;
        string Occupied() => T("Itch.Install.DestinationOccupied", "This path is already in use. Choose a new game folder.");
        string Unavailable() => T("Itch.Install.DestinationUnavailable", "Enter a full path with an available parent folder.");
        void ShowError(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }
        field.TextChanged += (_, _) => error.IsVisible = false;
        browse.Click += async (_, _) =>
        {
            var provider = StorageProvider ?? owner.StorageProvider;
            var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = T("Itch.Install.BrowseDestination", "Choose parent folder…"), AllowMultiple = false
            });
            if (folders.Count == 0 || !folders[0].Path.IsFile)
                return;
            try
            {
                pickedParent = StoreDirectoryDeletionHelper.CaptureDirectory(folders[0].Path.LocalPath);
                field.Text = Suggest(pickedParent.Value.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ItchException)
            {
                ShowError(Unavailable());
            }
        };
        if (archived == null && ShouldOfferInstall(item) && !item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreItchRetainedReceipt) &&
            await DesktopArchiveInstallSetup.CreateHintAsync(Workspace, itch: true, configured =>
            {
                alsoArchive.IsVisible = archivePath.IsVisible = true;
                alsoArchive.IsEnabled = configured.ItchArchiveIdentity != null;
                archivePath.Text = configured.EffectiveItchArchiveDirectory;
            }) is { } hint)
            details.Children.Insert(0, hint);

        var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Install.ChoosePackage", "Select an itch.io package"),
            choices, InstallationActionLabel, initial, details,
            choice => ConfirmDestinationAsync(choice, null), canConfirm: choice => choice.Upload.Supported,
            extraActions: archived == null ?
            [
                new(T("Itch.Picker.OpenPage", "Open on itch.io"), choice => storePage != null && choice.Upload.Status == ItchUploadStatus.External,
                    async (dialog, _) =>
                    {
                        if (!await SystemBrowserLauncher.TryOpenQuietlyAsync(storePage!, CancellationToken.None))
                            await ShowInfoDialog(dialog, T("Itch.Auth.BrowserFailed", "Could not open the system browser."));
                        return false;
                    }, ClosesOnSuccess: false),
                new(ExternalInstallationActionLabel, choice => !manualOnly && choice.Upload.CanProbeExternal,
                    async (dialog, choice) =>
                    {
                        if (provider == null || !await ConfirmDestinationAsync(choice, null, external: true))
                            return false;
                        try
                        {
                            using var busy = BeginBusyCursor(dialog);
                            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                            await provider.ProbeExternalPackageAsync(long.Parse(gameId, CultureInfo.InvariantCulture),
                                destination!, choice.Value.Platform, check.Token);
                            return true;
                        }
                        catch (ItchException exception)
                        {
                            ShowError(ItchIntegrationViewModel.TextFor(exception.Failure));
                        }
                        catch (OperationCanceledException)
                        {
                            ShowError(ItchIntegrationViewModel.TextFor(ItchFailure.Offline));
                        }
                        destination = null;
                        return false;
                    }),
                new(manualOnly ? T("Itch.Install.SelectDownloadedPackage", "Select downloaded package…") :
                    T("Itch.Install.LocalPackage", "Install local package…"), choice => choice.Upload.CanUseLocalPackage,
                    async (dialog, choice) =>
                    {
                        error.IsVisible = false;
                        var source = await ChooseLocalPackageAsync(dialog, item.Title, gameId, choice.Value, preferPortable, ShowError);
                        if (source == null) return false;
                        if (manualOnly)
                        {
                            try { source = source with { DisplayVersion = ItchArchiveMetadata.NormalizeVersion(version.Text) }; }
                            catch (ArgumentException)
                            {
                                ShowError(GameArchiveStrings.Get("VersionInvalid", "Enter up to 200 characters without control characters."));
                                return false;
                            }
                        }
                        return await ConfirmDestinationAsync(choice, source);
                    })
            ] : null);
        return (selected, destination);

        async Task<bool> ConfirmDestinationAsync(ItchChoiceDialog.Choice<ItchPackageSelection> choice, ItchLocalPackageSource? local,
            bool external = false)
        {
            try
            {
                var path = field.Text?.Trim() ?? "";
                if (!Path.IsPathFullyQualified(path))
                {
                    ShowError(Unavailable());
                    return false;
                }
                if (reserved.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
                {
                    ShowError(Occupied());
                    return false;
                }
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                var reopening = retainedPath != null && FileSystemPathIdentity.Equals(path, retainedPath) &&
                                LinuxFileSystemHelper.ReadEntryIdentity(path) != null;
                if (reopening && await FindSharedInstallGamesAsync(path, item) is not { Count: 0 })
                {
                    ShowError(Occupied());
                    return false;
                }
                var manually = manualLaunch.IsChecked == true;
                var archiveSettings = Workspace.Settings.Downloads;
                if (await Task.Run(() => GameArchiveConfiguration.ConflictsWithInstallation(archiveSettings, path, dataRoot) ||
                    StoreInstallPathHelper.TryResolveStoredPath(archiveSettings.EffectiveItchArchiveDirectory, out var archiveFolder, dataRoot) &&
                    ItchArchiveStore.Overlaps(archiveFolder, path)))
                    throw new ItchException(ItchFailure.ArchiveChanged);
                var archiveRequested = alsoArchive.IsChecked == true;
                var archiveTitle = ItchArchiveMetadata.Label(item.Title) ?? $"itch.io {gameId}";
                destination = await Task.Run(() =>
                {
                    (StoreDirectoryDeletionHelper.DirectoryIdentity Directory, ItchInstallReceipt Receipt)? previous =
                        reopening ? ReadRetainedInstallation(item, path, choice.Value.Platform) : null;
                    var replacement = previous == null ? null : new ItchReplacement(previous.Value.Receipt.Job,
                        previous.Value.Receipt.Sha256, previous.Value.Directory.Entry.Inode, previous.Value.Receipt.Upload,
                        previous.Value.Receipt.Build, previous.Value.Receipt.InstalledUpload?.Channel, RetainedFiles: true);
                    ItchArchiveOrder? archive = null;
                    if (archiveRequested)
                    {
                        var store = new ItchArchiveStore(dataRoot);
                        var volume = store.Current(archiveSettings);
                        if (ItchArchiveStore.Overlaps(store.Open(volume, archiveSettings).Path, path))
                            throw new ItchException(ItchFailure.ArchiveChanged);
                        archive = new(volume, archiveTitle, ItchArchiveOffer.From(choice.Value.Upload), Only: false);
                    }
                    return ItchDownloadPlan.Create(dataRoot, choice.Value, null, path, preferPortable, pickedParent, replacement,
                        replacement != null ? storedRetainedPath : null) with
                        { ChooseLaunchTarget = manually, LocalSource = local, ExternalDownload = external, Archive = archive, ArchivedSource = archived?.Source };
                });
                return true;
            }
            catch (ItchException exception) when (ArchiveOutcome(exception.Failure) is { } problem)
            {
                ShowError(ArchiveError(problem.Reason));
            }
            catch (ItchException exception) when (exception.Failure == ItchFailure.TargetOccupied)
            {
                ShowError(Occupied());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or ItchException)
            {
                ShowError(Unavailable());
            }
            return false;
        }
    }

    private async Task<ItchLocalPackageSource?> ChooseLocalPackageAsync(Window dialog, string title, string gameId,
        ItchPackageSelection selection, bool preferPortable, Action<string> showError, bool archiveOnly = false)
    {
        try
        {
            var files = await (StorageProvider ?? dialog.StorageProvider).OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("Itch.Install.SelectLocalArchive", "Select a downloaded archive"),
                FileTypeFilter = [ArchiveFileType(), FilePickerFileTypes.All],
                AllowMultiple = false
            });
            if (files.Count == 0)
                return null;
            if (files[0].TryGetLocalPath() is not { } path)
                throw new ItchException(ItchFailure.LocalSourceUnavailable);
            var source = await Task.Run(() => ItchLocalPackageSource.Capture(AppPaths.DataRoot, path, preferPortable));
            var upload = selection.Upload;
            var platform = ItchPlatform.Label(selection.Platform);
            var build = upload.BuildId is { } id ? "\n" + string.Format(CultureInfo.CurrentCulture,
                T("Itch.Install.LocalBuild", "Build ID {0}"), id) : "";
            var template = archiveOnly
                ? T("Itch.Archive.ConfirmLocal", "Archive ‘{0}’ for ‘{1}’?\n\nGame ID {2} · Upload ID {3} · {4}{5}\n\nYou confirm the association. itch.io has not verified the package.")
                : T("Itch.Install.ConfirmLocalPackage",
                    "Install the local archive ‘{0}’ for ‘{1}’?\n\nGame ID {2} · Upload ID {3} · {4}{5}\n\nYou confirm this association. itch.io has not verified that the file matches the selected upload.");
            var message = upload.Id == null
                ? string.Format(CultureInfo.CurrentCulture, T("Itch.Install.ConfirmManualDownload",
                    "Install ‘{0}’ for ‘{1}’ ({2})? You confirm the association. itch.io has not verified the package."),
                    Path.GetFileName(path), title, platform)
                : string.Format(CultureInfo.CurrentCulture, template,
                    Path.GetFileName(path), title, gameId, upload.Id, platform, build);
            return await ShowConfirmDialog(dialog, message) ? source : null;
        }
        catch (ItchException exception)
        {
            showError(ItchIntegrationViewModel.TextFor(exception.Failure));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            showError(ItchIntegrationViewModel.TextFor(ItchFailure.LocalSourceUnavailable));
        }
        return null;
    }

    private string InstallationActionLabel => Workspace.Settings.Downloads.DownloadManagerDisabled
        ? DownloadStrings.Install : T("Itch.Install.Enqueue", "Queue installation");

    private string ExternalInstallationActionLabel => Workspace.Settings.Downloads.DownloadManagerDisabled
        ? T("Itch.Install.DirectExternal", "Check and install external download")
        : T("Itch.Install.QueueExternal", "Check and queue external download");

    internal static ItchChoiceDialog.Choice<ItchPackageSelection>[] ManualPackageChoices() =>
        ItchPlatform.Values.Select(platform => new ItchChoiceDialog.Choice<ItchPackageSelection>(
                new(0, Guid.Empty, ManualUpload(platform, ItchUploadStatus.External), platform),
                ItchPlatform.Label(platform))).ToArray();

    private static ItchUpload ManualUpload(string platform, ItchUploadStatus status, long? upload = null,
        long? build = null, string? title = null, string? channel = null) =>
        new(upload, build, "", 0, null, platform == "linux", platform == "windows",
            status, title, channel, Html: platform == ItchPlatform.Browser);

    internal static IEnumerable<ItchChoiceDialog.Choice<ItchPackageSelection>> UploadChoices(ItchPackageList packages)
    {
        return packages.Uploads.SelectMany(ChoicesForUpload)
            .OrderBy(choice => choice.Value.Upload.Supported ? choice.Value.Platform == "linux" ? 0 : 1 : 2)
            .ThenByDescending(choice => choice.Value.Upload.VersionOrder)
            .ThenBy(choice => choice.Value.Upload.Prerelease)
            .ThenByDescending(choice => choice.Value.Upload.CreatedAt)
            .ThenBy(choice => choice.Value.Upload.Label, MediaSortHelper.NaturalStringComparer);

        IEnumerable<ItchChoiceDialog.Choice<ItchPackageSelection>> ChoicesForUpload(ItchUpload upload)
        {
            var platforms = new List<(string Id, string Label)>(3);
            if (upload.Linux) platforms.Add(("linux", "Linux"));
            if (upload.Windows) platforms.Add(("windows", "Windows"));
            if (upload.Html) platforms.Add((ItchPlatform.Browser, ItchPlatform.Label(ItchPlatform.Browser)));
            if (platforms.Count == 0)
                platforms.Add(("", string.Join(", ", new[] { upload.Mac ? "macOS" : "", upload.Android ? "Android" : "" }
                    .Where(value => value.Length > 0))));
            foreach (var (platform, platformLabel) in platforms)
            {
                var label = string.Join(" · ", new[]
                {
                    upload.Label ?? $"#{upload.Id}", platformLabel,
                    upload.Size > 0 ? StoreDiskSpaceHelper.FormatByteSize(upload.Size) : "", upload.Version ?? "",
                    upload.BuildId is { } build ? string.Format(CultureInfo.CurrentCulture, T("Itch.Install.LocalBuild", "Build ID {0}"), build) : "",
                    UploadStatusText(upload)
                }.Where(value => value.Length > 0));
                yield return new ItchChoiceDialog.Choice<ItchPackageSelection>(
                    new(packages.AccountId, packages.Session, upload, platform), label,
                    upload.Supported || upload.CanUseLocalPackage || upload.Status == ItchUploadStatus.External && packages.StorePage != null);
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

    private async Task<ItchChoiceDialog.Choice<string?>?> ChooseRunnerAsync(Window owner, MediaItem item, bool continuing = false)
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
            continuing ? T("Itch.Archive.Continue", "Continue") : InstallationActionLabel, choices.FirstOrDefault(choice => choice.Value == preferred) ??
            (choices.Count == 1 ? choices[0] : null));
    }

    private static string? ResolveRunner(RunnerVersionConfig runner)
    {
        var executable = RunnerVersionPathHelper.ResolveExecutablePath(runner.Kind, runner.Path);
        if (executable == null || !File.Exists(executable))
            return null;
        if (runner.Kind == RunnerVersionKind.Proton)
            return EnvironmentPathHelper.TryFindExecutableInCurrentPath("umu-run") == null ? null : "umu-run";
        var stored = StoreInstallPathHelper.ToStoredPath(executable, preferPortablePath: true);
        return string.IsNullOrEmpty(Path.GetDirectoryName(stored)) ? Path.Combine(".", stored) : stored;
    }

    internal async Task<DownloadOutcome> ExecuteInstallAsync(MediaItem item, DownloadExecution execution, CancellationToken ct)
    {
        if (ProductKey(item) != execution.Job.StoreGameId || execution.Job.Itch == null)
            return new DownloadOutcome(DownloadState.Failed, DownloadReason.GameUnavailable);

        var operation = new ItchInstallation(AppPaths.DataRoot, execution.Job);
        var replacing = operation.Plan.Replacement != null;
        var published = false;
        try
        {
            var root = await Task.Run(operation.Target, ct);
            if (await Task.Run(() => GameArchiveConfiguration.ConflictsWithInstallation(execution.Settings, Path.Combine(root.Path, operation.FinalName), AppPaths.DataRoot), ct))
                throw new ItchException(ItchFailure.ArchiveChanged);
            var receipt = await Task.Run(() => operation.Recover(root), ct);
            published = receipt != null;
            if (receipt == null && !(replacing ? MatchesPreviousItem(item, operation) : ShouldOfferInstall(item)))
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.UnsafeDirectory);
            if (replacing && receipt == null)
                await Task.Run(() => operation.OpenPrevious(root), ct);

            var keepConfiguration = HasRetainedConfiguration(item, execution.Job.Platform);
            var runnerSelected = execution.Job.Itch.RunnerSelected || execution.Job.Itch.RunnerId != null ||
                execution.Job.Itch.LocalSource == null && execution.Job.Itch.ArchivedSource?.Origin != ItchArchiveOrigin.Manual;
            var runner = !replacing && !keepConfiguration && execution.Job.Platform == "windows"
                ? execution.Job.Itch.RunnerId is { } id
                    ? Workspace.Settings.RunnerVersions.FirstOrDefault(config => config.Id == id)
                    : null
                : null;
            var launcher = !replacing && !keepConfiguration && execution.Job.Platform == "windows"
                ? runner != null ? ResolveRunner(runner) :
                  runnerSelected && execution.Job.Itch.RunnerId == null && EnvironmentPathHelper.TryFindExecutableInCurrentPath("wine") != null
                    ? "wine" : null
                : null;
            async Task<bool> EnsureRunnerAsync(ItchLaunchTarget launch)
            {
                if (replacing || keepConfiguration || launch.Browser || execution.Job.Platform != "windows")
                    return true;
                if (launcher != null) return true;
                if (runnerSelected || CurrentWindow is not { IsVisible: true } owner ||
                    await ChooseRunnerAsync(owner, item, continuing: true) is not { } choice)
                    return false;
                runner = choice.Value == null ? null : Workspace.Settings.RunnerVersions.FirstOrDefault(config => config.Id == choice.Value);
                launcher = runner != null ? ResolveRunner(runner) :
                    choice.Value == null && EnvironmentPathHelper.TryFindExecutableInCurrentPath("wine") != null ? "wine" : null;
                return launcher != null && downloads.RecordItchRunner(execution.Job.Id, choice.Value);
            }

            if (receipt == null)
            {
                if ((operation.Plan.Archive?.Target ?? operation.Plan.ArchivedSource?.Target) is { } archiveTarget &&
                    ItchArchiveStore.Overlaps(new ItchArchiveStore(AppPaths.DataRoot).Open(archiveTarget, execution.Settings).Path,
                        Path.Combine(root.Path, operation.FinalName)))
                    throw new ItchException(ItchFailure.ArchiveChanged);
                var result = await PrepareAndPublishAsync(item, operation, root, execution, EnsureRunnerAsync, ct);
                if (result.Deferred is { } reason)
                    return new DownloadOutcome(reason switch
                    {
                        DownloadReason.GameActive => DownloadState.WaitingForGame,
                        DownloadReason.ItchSharedDirectory or DownloadReason.ItchRunnerUnavailable => DownloadState.Failed,
                        DownloadReason.ItchReplacementConflict or DownloadReason.ItchLaunchChoice => DownloadState.Paused,
                        _ => DownloadState.Queued
                    }, reason);
                receipt = result.Receipt;
                published = receipt != null;
            }
            else if (!await EnsureRunnerAsync(receipt.Launch))
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.ItchRunnerUnavailable);
            else if (!execution.BeginInstallation())
                return replacing && downloads.IsPlaying(item.Id)
                    ? new DownloadOutcome(DownloadState.WaitingForGame, DownloadReason.GameActive)
                    : new DownloadOutcome(DownloadState.Queued);

            if (receipt == null)
                return new DownloadOutcome(DownloadState.Paused, DownloadReason.ItchLaunchChoice);
            if (Workspace.FindParentNode(item) is not { } node || ProductKey(item) != receipt.ProductKey)
                return new DownloadOutcome(DownloadState.Failed, replacing ? DownloadReason.ItchCommitPending : DownloadReason.GameUnavailable);

            var alreadyApplied = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallationReceipt) == receipt.Job.ToString("N") &&
                                 item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) == operation.StoredPath;
            if (!alreadyApplied)
            {
                if (!(replacing ? MatchesPreviousItem(item, operation) : ShouldOfferInstall(item)))
                {
                    if (replacing)
                        return new DownloadOutcome(DownloadState.Failed, DownloadReason.ItchCommitPending);
                    return new DownloadOutcome(DownloadState.Failed, DownloadReason.UnsafeDirectory);
                }
                if (replacing && operation.Plan.Replacement?.RetainedFiles != true)
                {
                    ApplyReplacementReceipt(item, receipt);
                    if (receipt.Launch.Browser) ApplyBrowserStart(item, operation.StoredPath, receipt.Launch);
                }
                else
                    ApplyInstallation(item, operation, receipt, launcher, runner);
            }

            var installed = new InstalledGameVersion(item.Id, DownloadStore.Itch, receipt.ProductKey, receipt.Sha256, receipt.Platform);
            var saved = await SaveInstalledGameAsync(item, installed, installationToken: receipt.Job);
            await RefreshItemPresentationAsync(node);
            NotifyPlayAvailabilityChanged();
            return new DownloadOutcome(DownloadState.Completed, saved ? DownloadReason.None : DownloadReason.SavePending,
                Installation: installed with { Receipt = StoreInstallationReceipt.Read(item)?.Receipt });
        }
        catch (ItchException exception)
        {
            if (replacing && published)
                return new DownloadOutcome(DownloadState.Failed, DownloadReason.ItchCommitPending);
            if (ArchiveOutcome(exception.Failure) is { } archive)
                return archive;
            return exception.Failure switch
            {
                ItchFailure.AccountChanged or ItchFailure.SignedOut => new(DownloadState.Failed, DownloadReason.ItchAccountChanged),
                ItchFailure.InvalidCredentials or ItchFailure.ApiKeyRejected => new(DownloadState.Failed, DownloadReason.SignIn),
                ItchFailure.Forbidden or ItchFailure.DownloadDenied => new(DownloadState.Failed, DownloadReason.ItchDownloadDenied),
                ItchFailure.Offline => new(DownloadState.Failed, DownloadReason.NetworkFailure),
                ItchFailure.TargetUnavailable => new(DownloadState.WaitingForSpace, DownloadReason.ItchTargetUnavailable),
                ItchFailure.InsufficientSpace => new(DownloadState.WaitingForSpace, DownloadReason.InstallationSpace),
                ItchFailure.InsufficientDownloadSpace => new(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace),
                ItchFailure.InvalidPackage => new(DownloadState.Failed, DownloadReason.ItchInvalidPackage),
                ItchFailure.NoStartTarget => new(DownloadState.Failed, DownloadReason.ItchNoStartTarget),
                ItchFailure.LocalSourceUnavailable => new(DownloadState.Failed, DownloadReason.ItchLocalSourceUnavailable),
                ItchFailure.LocalSourceChanged => new(DownloadState.Failed, DownloadReason.ItchLocalSourceChanged),
                ItchFailure.ExternalUnsafeAddress => new(DownloadState.Failed, DownloadReason.ItchExternalUnsafeAddress),
                ItchFailure.ExternalBrowserRequired => new(DownloadState.Failed, DownloadReason.ItchExternalBrowserRequired),
                ItchFailure.ExternalUnsupportedArchive => new(DownloadState.Failed, DownloadReason.ItchExternalUnsupportedArchive),
                ItchFailure.TargetOccupied => new(DownloadState.Failed, DownloadReason.UnsafeDirectory),
                ItchFailure.ItchTreeUnsupported => new(DownloadState.Failed, DownloadReason.ItchTreeUnsupported),
                ItchFailure.ItchTreeChanged => new(DownloadState.Failed, DownloadReason.ItchTreeChanged),
                ItchFailure.ItchLaunchChanged => new(DownloadState.Failed, DownloadReason.ItchLaunchChanged),
                ItchFailure.ItchCommitPending => new(DownloadState.Failed, DownloadReason.ItchCommitPending),
                ItchFailure.ItchGameActive => new(DownloadState.WaitingForGame, DownloadReason.GameActive),
                _ => new(DownloadState.Failed, DownloadReason.OperationFailed)
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new DownloadOutcome(DownloadState.Failed, replacing && published ? DownloadReason.ItchCommitPending : DownloadReason.ItchTargetUnavailable);
        }
    }

    private async Task<(ItchInstallReceipt? Receipt, DownloadReason? Deferred)> PrepareAndPublishAsync(MediaItem item, ItchInstallation operation,
        StoreDirectoryDeletionHelper.DirectoryIdentity root, DownloadExecution execution,
        Func<ItchLaunchTarget, Task<bool>> ensureRunner, CancellationToken ct)
    {
        var work = await Task.Run(() => operation.OpenWorkAsync(root, ct), ct);
        var local = operation.Plan.LocalSource != null || operation.Plan.ArchivedSource != null;
        var prepared = await PreparePackageAsync(operation, work, execution, ct);
        using var input = prepared.Input;
        var package = prepared.Package;
        ItchExtractedTree candidate;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (operation.Plan.Replacement == null && !execution.BeginInstallation())
                return (null, DownloadReason.None);
            var extractionToken = operation.Plan.Replacement == null ? CancellationToken.None : ct;
            candidate = await Task.Run(() => operation.Extract(root, work, input, extractionToken), extractionToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException ||
                                          exception is ItchException { Failure: ItchFailure.InvalidPackage })
        {
            if (!local && operation.Plan.Archive == null)
                await Task.Run(() => operation.InvalidatePackage(work));
            throw new ItchException(ItchFailure.InvalidPackage);
        }

        try
        {
            if (operation.Plan.Replacement != null)
            {
                var (receipt, reason) = await ReplaceInstallationAsync(item, operation, root, work, candidate, package, input, execution, ct);
                return (receipt, receipt == null ? reason : null);
            }
            var target = await PickLaunchTargetAsync(operation, candidate, package);
            if (target == null)
                return (null, null);
            if (!await ensureRunner(target))
                return (null, DownloadReason.ItchRunnerUnavailable);

            return (await Task.Run(() => operation.Publish(root, candidate, package, target, input)), null);
        }
        finally
        {
            await Task.Run(() => operation.DiscardCandidate(root, work));
        }
    }

    private async Task<(ItchPackageFile Input, ItchLocalPackage Package)> PreparePackageAsync(ItchInstallation operation,
        StoreDirectoryDeletionHelper.DirectoryIdentity work, DownloadExecution execution, CancellationToken ct)
    {
        if (operation.Plan.ArchivedSource is { } source)
        {
            var (archivedInput, expectedPackage) = await Task.Run(() => new ItchArchiveStore(AppPaths.DataRoot).OpenSource(source,
                operation.ProductKey, operation.Plan.UploadId, operation.Plan.BuildId, execution.Job.Platform!, execution.Settings), ct);
            try
            {
                await Task.Run(() => archivedInput.HashAsync(expectedPackage, execution.Progress, ct), ct);
                return (archivedInput, expectedPackage);
            }
            catch
            {
                archivedInput.Dispose();
                throw;
            }
        }
        var archive = operation.Plan.Archive == null ? null : new ItchArchiveStore(AppPaths.DataRoot);
        var proof = archive == null ? null : await Task.Run(() => ItchInstallation.ReadPackage(work), ct);
        if (archive != null && await Task.Run(() => archive.RecoverAsync(execution.Job, execution.Settings, ct, publishedProof: proof), ct) is { } recovered)
        {
            if (recovered.CleanupPending) await downloads.FinishItchArchivePublicationAsync(execution.Job.Id);
            ArchiveChanged?.Invoke(recovered.Receipt.ProductKey);
            var expected = recovered.Receipt.Package;
            var metadata = proof != null && proof.Sha256 == expected.Sha256 && proof.Length == expected.Length ? proof : expected;
            return (await OpenArchivedInputAsync(recovered, metadata), metadata with { DisplayVersion = recovered.ManualVersion, ArchiveGeneration = recovered.Receipt.Generation });
        }
        if (operation.Plan.TechnicalSourceKey(operation.ProductKey, execution.Job.Platform!) != null &&
            !execution.Settings.GameArchiveDisabled && execution.Settings.ItchArchiveIdentity != null)
        {
            var store = archive ?? new ItchArchiveStore(AppPaths.DataRoot);
            ItchArchiveStore.Entry[] candidates;
            try
            {
                candidates = await Task.Run(() => store.FindSourceCandidates(execution.Settings, operation.ProductKey,
                    execution.Job.Platform!, operation.Plan, ct), ct);
            }
            catch (ItchException) when (archive == null) { candidates = []; }
            if (operation.Plan.BuildId == null && candidates.Length != 0 && operation.Plan.Archive?.SourceValidator == null)
            {
                // A classic upload can be replaced without a new upload ID.
                // Reuse a provider package only with a fresh scoped validator.
                var identity = provider == null ? null : await provider.ReadDownloadValidatorAsync(
                    operation.GameId!.Value, operation.Plan, execution.Job.Platform!, ct);
                candidates = candidates.Where(entry => identity != null &&
                    ItchArchiveStore.HasValidator(entry, identity)).ToArray();
            }
            if (candidates.FirstOrDefault() is { } available)
            {
                var (reusedInput, package) = await Task.Run(() => store.OpenSource(available.Source, available.ProductKey,
                    available.Receipt.UploadId, available.Receipt.BuildId, available.Receipt.Platform, execution.Settings), ct);
                try
                {
                    if (execution.Job.Itch?.Archive?.Only != true)
                        await Task.Run(() => reusedInput.HashAsync(package, execution.Progress, ct), ct);
                    return (reusedInput, package);
                }
                catch { reusedInput.Dispose(); throw; }
            }
        }
        var local = operation.Plan.LocalSource != null;
        ItchLocalPackage? downloaded = null;
        if (!local)
        {
            if (provider == null)
                throw new ItchException(ItchFailure.Unavailable);
            downloaded = await Task.Run(() => ItchInstallation.ReadPackage(work), ct) ??
                await provider.DownloadPackageAsync(operation.GameId ?? throw new ItchException(ItchFailure.DownloadDenied), operation.Plan, execution.Job.Platform!, work,
                    execution.Settings.BytesPerSecond, execution.Progress, reason =>
                    {
                        try
                        {
                            errors.Report(new ErrorReport("Itch.DownloadRestarted", ErrorSeverity.Diagnostic,
                                nameof(ItchPackageTransfer), $"The itch.io download restarted from byte zero. {reason}",
                                CorrelationId: execution.Job.Id.ToString("N")));
                        }
                        catch { /* Diagnostics must not interrupt a download. */ }
                    }, ct);
        }

        var input = await Task.Run(() =>
        {
            try { return operation.OpenPackage(work); }
            catch (ItchException exception) when (!local && exception.Failure == ItchFailure.InvalidPackage)
            {
                operation.InvalidatePackage(work);
                throw;
            }
        }, ct);
        try
        {
            var package = await Task.Run(() => input.HashAsync(downloaded, local ? execution.Progress : null, ct), ct);
            if (local && operation.Plan.LocalSource!.DisplayVersion is { } manualVersion)
                package = package with { DisplayVersion = manualVersion };
            if (!local && !await provider!.IsDownloadSessionCurrentAsync(operation.Plan, ct))
                throw new ItchException(ItchFailure.AccountChanged);
            if (archive == null)
            {
                if (!execution.Settings.GameArchiveDisabled && !local && downloads.PendingItchArchive(execution.Job, package) is { } order)
                {
                    var store = new ItchArchiveStore(AppPaths.DataRoot);
                    try
                    {
                        if (order.Itch!.Archive!.Update == null ||
                            await Task.Run(() => store.CheckOrder(execution.Settings, order.Itch.Archive, ct), ct) is { CanDownload: true })
                        {
                            var publication = await Task.Run(async () =>
                            {
                                using var sharedInput = ItchPackageFile.Open(work, "package", manual: true);
                                input.Verify();
                                if (input.Stamp != sharedInput.Stamp) throw new ItchException(ItchFailure.InvalidPackage);
                                return await store.PublishAsync(order, sharedInput, package, execution.Settings, ct,
                                    beforePublish: () =>
                                    {
                                        if (downloads.PendingItchArchive(execution.Job, package)?.Id != order.Id)
                                            throw new ItchException(ItchFailure.ArchiveChanged);
                                    });
                            }, ct);
                            package = package with { DisplayVersion = publication.ManualVersion, ArchiveGeneration = publication.Receipt.Generation };
                            if (publication.CleanupPending) await downloads.FinishItchArchivePublicationAsync(execution.Job.Id);
                            ArchiveChanged?.Invoke(publication.Receipt.ProductKey);
                        }
                    }
                    catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException)
                    {
                        // The independent archive order remains queued if its medium or scope changed.
                        input.Verify();
                    }
                }
                return (input, package);
            }
            var published = await Task.Run(() => archive.PublishAsync(execution.Job, input, package, execution.Settings, ct), ct);
            if (published.CleanupPending) await downloads.FinishItchArchivePublicationAsync(execution.Job.Id);
            package = package with { DisplayVersion = published.ManualVersion, ArchiveGeneration = published.Receipt.Generation };
            await Task.Run(() => ItchPackageTransfer.WriteRecord(work, Path.Combine(work.Path, "package.json"), package, ItchPackageTransfer.MaxPackageRecordBytes), ct);
            ArchiveChanged?.Invoke(published.Receipt.ProductKey);
            input.Dispose();
            return (await OpenArchivedInputAsync(published, package), package);
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException ||
                                          exception is ItchException { Failure: ItchFailure.InvalidPackage })
        {
            input.Dispose();
            if (!local)
                operation.InvalidatePackage(work);
            throw new ItchException(ItchFailure.InvalidPackage);
        }
        catch
        {
            input.Dispose();
            throw;
        }

        async Task<ItchPackageFile> OpenArchivedInputAsync(ItchArchiveStore.Published publication, ItchLocalPackage expected)
        {
            var receipt = publication.Receipt;
            var source = new ItchArchivedSource(operation.Plan.Archive!.Target, receipt.Generation, receipt.Sha256, receipt.Origin, receipt.ProductKey);
            var (archivedInput, _) = await Task.Run(() => archive!.OpenSource(source, receipt.ProductKey,
                receipt.UploadId, receipt.BuildId, receipt.Platform, execution.Settings), ct);
            try
            {
                if (execution.Job.Itch?.Archive?.Only == false)
                    await Task.Run(() => archivedInput.HashAsync(expected, null, ct), ct);
                return archivedInput;
            }
            catch
            {
                archivedInput.Dispose();
                throw;
            }
        }
    }

    private async Task<ItchLaunchTarget?> PickLaunchTargetAsync(ItchInstallation operation,
        ItchExtractedTree candidate, ItchLocalPackage package, bool browserOnly = false)
    {
        var platform = browserOnly ? ItchPlatform.Browser : operation.Platform!;
        var allowBrowser = operation.Plan.LocalSource != null || operation.Plan.ArchivedSource?.Origin == ItchArchiveOrigin.Manual;
        var targets = await Task.Run(() => ItchLaunchTarget.Find(candidate.Directory, platform, package.LaunchTargets, includeBrowser: allowBrowser));
        if (targets.All(target => target.Blocked))
            throw new ItchException(ItchFailure.NoStartTarget);
        var automatic = ItchLaunchTarget.AutomaticChoice(targets);
        var target = operation.Plan.ChooseLaunchTarget ? null : automatic;
        if (target == null && CurrentWindow is { IsVisible: true } owner)
        {
            var recommended = automatic ?? targets.FirstOrDefault(option => !option.Helper);
            var choices = targets.Select(option => new ItchChoiceDialog.Choice<ItchLaunchTarget>(option,
                DescribeLaunchTarget(option, ReferenceEquals(option, recommended)), !option.Blocked)).ToArray();
            target = (await ItchChoiceDialog.ChooseAsync(owner,
                T("Itch.Install.ChooseStartTarget", "Choose how to start the game"), choices,
                T("Itch.Install.ConfirmStartTarget", "Use this start file"),
                choices.FirstOrDefault(choice => ReferenceEquals(choice.Value, recommended))))?.Value;
        }
        return target;
    }

    private static bool HasRetainedConfiguration(MediaItem item, string? platform) =>
        item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreItchRetainedReceipt) &&
        item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform) == platform;

    private static (StoreDirectoryDeletionHelper.DirectoryIdentity Directory, ItchInstallReceipt Receipt)
        ReadRetainedInstallation(MediaItem item, string path, string platform)
    {
        if (!HasRetainedConfiguration(item, platform))
            throw new ItchException(ItchFailure.TargetOccupied);
        var directory = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true);
        var receipt = ItchInstallation.ReadReceipt(directory);
        if (receipt == null || receipt.Job.ToString("N") != item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchRetainedReceipt) ||
            receipt.Item != item.Id || receipt.ProductKey != ProductKey(item) || receipt.Platform != platform ||
            !ItchPackageTransfer.IsValidHash(receipt.Sha256) ||
            receipt.Sha256 != item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchRetainedRevision))
            throw new ItchException(ItchFailure.TargetOccupied);
        return (directory, receipt);
    }

    internal static string DescribeLaunchTarget(ItchLaunchTarget target, bool recommended)
    {
        var kind = target.Kind switch
        {
            ItchExecutableKind.Elf => T("Itch.Launch.Elf", "Native Linux program (ELF)"),
            ItchExecutableKind.Windows => T("Itch.Launch.Windows", "Windows program"),
            ItchExecutableKind.Html => T("Itch.Launch.Html", "HTML5 start page"),
            _ => T("Itch.Launch.Script", "Start script")
        };
        var function = target.Blocked ? T("Itch.Launch.Setup", "Installer or uninstaller unavailable as a start program") :
            target.Helper ? T("Itch.Launch.Helper", "Helper program") :
            target.Wraps != null ? string.Format(CultureInfo.CurrentCulture,
                T("Itch.Launch.Wrapper", "Prepares the runtime and starts {0}"), target.Wraps) :
            target.Declared ? T("Itch.Launch.Manifest", "Declared by the game manifest") :
            target.InProviderAnalysis ? T("Itch.Launch.Metadata", "Listed in the itch.io launch metadata") :
            target.Kind == ItchExecutableKind.Script ? T("Itch.Launch.ScriptUnverified", "Script purpose could not be verified") :
            T("Itch.Launch.Direct", "Starts the program directly");
        var label = string.Join(" · ", new[]
        {
            recommended ? T("Itch.Launch.Recommended", "Recommended") : "",
            ItchUpload.ReadDisplayLabel(target.ActionName) ?? "", target.Path, kind
        }.Where(value => value.Length > 0));
        return $"{label}\n{function}";
    }

    internal static void ApplyInstallation(MediaItem item, ItchInstallation operation, ItchInstallReceipt receipt,
        string? launcher, RunnerVersionConfig? runner)
    {
        var keepConfiguration = HasRetainedConfiguration(item, receipt.Platform);
        var retainedPath = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchRetainedPath);
        var keepWorkingDirectory = keepConfiguration && (retainedPath == operation.StoredPath ||
            StoreInstallPathHelper.TryResolveStoredPath(item.WorkingDirectory, out var working) &&
            (!StoreInstallPathHelper.TryResolveStoredPath(retainedPath, out var old) || !StoreMutationSafety.Contains(old, working)));
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = operation.StoredPath;
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = receipt.Platform;
        ApplyReplacementReceipt(item, receipt);
        if (receipt.Launch.Browser)
        {
            ApplyBrowserStart(item, operation.StoredPath, receipt.Launch);
            return;
        }
        item.Files = [new MediaFileRef
        {
            Kind = Path.IsPathRooted(operation.StoredPath) ? MediaFileKind.Absolute : MediaFileKind.LibraryRelative,
            Index = 1,
            Path = Path.Combine(operation.StoredPath, receipt.Launch.Path)
        }];
        if (!keepWorkingDirectory || string.IsNullOrWhiteSpace(item.WorkingDirectory))
            item.WorkingDirectory = string.IsNullOrEmpty(receipt.Launch.Directory)
                ? operation.StoredPath : Path.Combine(operation.StoredPath, receipt.Launch.Directory);
        if (keepConfiguration)
            return;
        item.MediaType = receipt.Platform == "linux" ? MediaType.Native : MediaType.Emulator;
        item.EmulatorId = null;
        item.LauncherPath = launcher;
        var arguments = string.Join(" ", receipt.Launch.Arguments.Select(GogPlayTaskParser.QuoteArgumentIfNeeded));
        item.LauncherArgs = launcher == null ? arguments : ("{file} " + arguments).TrimEnd();
        item.RunnerVersionId = runner?.Id;
        if (launcher != null && string.IsNullOrWhiteSpace(item.PrefixPath))
            item.PrefixPath = Path.Combine("Prefixes", $"itchio_{operation.ProductKey}");
    }

    private static void ApplyBrowserStart(MediaItem item, string storedPath, ItchLaunchTarget launch)
    {
        item.Files = [new MediaFileRef
        {
            Kind = Path.IsPathRooted(storedPath) ? MediaFileKind.Absolute : MediaFileKind.LibraryRelative,
            Index = 1,
            Path = Path.Combine(storedPath, launch.Path)
        }];
        item.WorkingDirectory = Path.Combine(storedPath, Path.GetDirectoryName(launch.Path) ?? "");
        item.MediaType = MediaType.Native;
        item.EmulatorId = null;
        item.LauncherPath = null;
        item.LauncherArgs = "";
        item.RunnerVersionId = null;
    }

}
