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
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Services.Stores;
using Retromind.Models;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopItchWorkflow
{
    private enum ArchiveAction { Download, Browse, Import, Configure }

    internal async Task ShowArchiveAsync(Window owner)
    {
        using var guard = TryBeginStoreOperation();
        if (guard == null)
            return;
        var store = new ItchArchiveStore(AppPaths.DataRoot);
        while (owner.IsVisible)
        {
            var configured = Workspace.Settings.Downloads.ItchArchiveIdentity != null;
            var actions = new ItchChoiceDialog.Choice<ArchiveAction>[]
            {
                new(ArchiveAction.Download, T("Itch.Archive.Download", "Download a package into the archive"), configured),
                new(ArchiveAction.Browse, T("Itch.Archive.Browse", "Show archived versions"), configured),
                new(ArchiveAction.Import, T("Itch.Archive.Import", "Import existing packages"), configured),
                new(ArchiveAction.Configure, T("Itch.Archive.Configure", "Choose or reconnect an archive folder"))
            };
            var title = T("Itch.Archive.Title", "itch.io offline archive");
            var path = Workspace.Settings.Downloads.ItchArchiveDirectory;
            var details = new TextBlock { Text = path ?? T("Itch.Archive.Unconfigured", "Choose a dedicated folder to use as your itch.io archive."),
                TextWrapping = TextWrapping.Wrap };
            var action = await ItchChoiceDialog.ChooseAsync(owner, title, actions, T("Itch.Archive.Continue", "Continue"),
                actions[configured ? 1 : 3], details);
            if (action == null)
                return;
            try
            {
                switch (action.Value)
                {
                    case ArchiveAction.Configure:
                        await ConfigureArchiveAsync(owner, store);
                        break;
                    case ArchiveAction.Browse:
                        if (await BrowseArchiveAsync(owner, store))
                            return;
                        break;
                    case ArchiveAction.Import:
                        if (await ImportArchivePackagesAsync(owner, store))
                            return;
                        break;
                    case ArchiveAction.Download:
                        if (await QueueArchiveAsync(owner, store))
                            return;
                        break;
                }
            }
            catch (ItchException exception)
            {
                await ShowInfoDialog(owner, ArchiveOutcome(exception.Failure) is { } problem ? ArchiveError(problem.Reason) :
                    exception.Failure == ItchFailure.TargetOccupied
                        ? T("Itch.Archive.FolderOccupied", "Choose an empty folder or an existing Retromind itch.io archive.")
                        : ItchIntegrationViewModel.TextFor(exception.Failure));
            }
            catch (OperationCanceledException)
            {
                await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(ItchFailure.Offline));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                await ShowInfoDialog(owner, ArchiveError(DownloadReason.ItchArchiveChanged));
            }
        }
    }

    private async Task ConfigureArchiveAsync(Window owner, ItchArchiveStore store)
    {
        var folders = await (StorageProvider ?? owner.StorageProvider).OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("Itch.Archive.Configure", "Choose or reconnect an archive folder"), AllowMultiple = false
        });
        if (folders.Count == 0 || !folders[0].Path.IsFile)
            return;
        var path = folders[0].Path.LocalPath;
        var snapshot = StorePrefixUsage.Capture(RootItems, null, Workspace.Settings);
        if (await Task.Run(() => new StorePrefixUsage(path, separatePrefix: false,
                new AppSettings { PreferPortableLaunchPaths = snapshot.PreferPortableLaunchPaths }).IsUsed(snapshot)))
        {
            await ShowInfoDialog(owner, T("Itch.Archive.FolderInUse", "A library installation, asset or prefix already uses this folder."));
            return;
        }
        if (!await ShowConfirmDialog(owner, string.Format(T("Itch.Archive.ConfirmFolder",
                "Use this folder as the itch.io archive?\n{0}\n\nExisting orders remain bound to their confirmed archive."), path)))
            return;
        var settings = Workspace.Settings.Downloads;
        var portable = Workspace.Settings.PreferPortableLaunchPaths;
        ItchArchiveTarget volume;
        try { volume = await Task.Run(() => store.Configure(path, portable, settings)); }
        catch (ItchException exception) when (exception.Failure == ItchFailure.TargetOccupied)
        {
            if (!await ShowConfirmDialog(owner, T("Itch.Archive.InitializeExisting",
                    "Initialize this folder as an itch.io archive? Keep the existing files and folders, then import packages to register them.")))
                return;
            volume = await Task.Run(() => store.Configure(path, portable, settings, importExisting: true));
        }
        settings = Workspace.Settings.Downloads with
        {
            ItchArchiveDirectory = volume.Path, ItchArchiveIdentity = volume.Id,
            ItchArchiveInode = volume.Inode, ItchArchiveFileSystem = volume.FileSystem
        };
        Workspace.Settings.Downloads = settings;
        downloads.UpdateSettings(settings);
        Workspace.SaveSettingsOnly?.Invoke();
    }

    private async Task<bool> BrowseArchiveAsync(Window owner, ItchArchiveStore store)
    {
        var settings = Workspace.Settings.Downloads;
        var entries = await Task.Run(() => store.List(settings));
        if (entries.Length == 0)
        {
            await ShowInfoDialog(owner, T("Itch.Archive.Empty", "This itch.io archive has no published packages."));
            return false;
        }
        var choices = entries.Select(entry => new ItchChoiceDialog.Choice<ItchArchiveStore.Entry>(entry, ArchiveEntryText(entry))).ToArray();
        var chosen = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Archive.Browse", "Show archived versions"), choices,
            T("Itch.Archive.Install", "Install archived package…"), choices[0], canConfirm: entry => entry.Available,
            extraActions:
            [
                new(T("Itch.Archive.Details", "Show package details"), _ => true, async (dialog, choice) =>
                {
                    var entry = choice.Value.Receipt;
                    var evidence = entry.Evidence.Validator == null
                        ? T("Itch.Archive.NoValidator", "No strong HTTP validator was available.")
                        : T("Itch.Archive.Validator", "A strong HTTP validator is recorded for the artifact and its resource.");
                    await ShowInfoDialog(dialog, $"{ArchiveEntryText(choice.Value)}\n{entry.PackagePath}\n\n" +
                        string.Format(CultureInfo.CurrentCulture, T("Itch.Archive.PackageDetails", "Game ID {0} · Upload ID {1} · {2:N0} bytes\nLocal SHA-256\n{3}"),
                            entry.GameId, entry.UploadId, entry.Length, entry.Sha256) + "\n\n" + evidence);
                    return true;
                }, ClosesOnSuccess: false)
            ]);
        return chosen != null && await QueueFromArchiveAsync(owner, chosen.Value);
    }

    private async Task<bool> QueueArchiveAsync(Window owner, ItchArchiveStore store)
    {
        var settings = Workspace.Settings.Downloads;
        var target = await Task.Run(() => store.Current(settings));
        var snapshot = await LoadAsync(owner);
        if (snapshot == null)
            return false;
        var games = snapshot.Value.Catalog.Games.Where(game =>
            game.Availability.HasFlag(StoreGameAvailability.Owned) ||
            game.Availability.HasFlag(StoreGameAvailability.Free) && !game.Availability.HasFlag(StoreGameAvailability.UnclaimedBundle)).ToArray();
        if (games.Length == 0)
        {
            await ShowInfoDialog(owner, T("Itch.Archive.NoGames", "No accessible itch.io games were found in your catalogue."));
            return false;
        }
        using var picker = new GogPickerDialogViewModel(games, new HashSet<string>(), new Dictionary<string, int>(),
            singleSelection: true, providerId: StoreProviderIds.Itch, providerDisplayName: "itch.io",
            selectionText: T("Itch.Archive.SelectGame", "Choose a package for this game"));
        var dialog = new GogPickerDialogView { DataContext = picker };
        picker.RequestClose += accepted => dialog.Close(accepted);
        if (!await dialog.ShowDialog<bool>(owner) || picker.GetSelectedGames().SingleOrDefault() is not { } game ||
            snapshot.Value.Revision != provider!.AccountRevision)
            return false;
        var gameId = long.Parse(game.StoreGameId, CultureInfo.InvariantCulture);
        ItchPackageList packages;
        using (BeginBusyCursor(owner))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
            packages = await provider.GetPackagesAsync(gameId, timeout.Token);
        var choices = UploadChoices(packages).ToArray();
        if (choices.Length == 0)
        {
            await ShowInfoDialog(owner, T("Itch.Install.NoPackage", "No downloadable package is available to this account."));
            return false;
        }
        var title = ItchArchiveMetadata.Label(game.Title) ?? $"itch.io {gameId}";
        ItchDownloadPlan Plan(ItchPackageSelection selection) => ItchDownloadPlan.ForArchive(selection,
            new(target, title, ItchArchiveOffer.From(selection.Upload), Only: true));
        ItchDownloadPlan? plan = null;
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var detail = new StackPanel { Children = { new TextBlock { Text = target.Path, TextWrapping = TextWrapping.Wrap }, error } };
        var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Install.ChoosePackage", "Select an itch.io package"), choices,
            T("Itch.Archive.Enqueue", "Queue archive download"), choices.FirstOrDefault(choice => choice.Value.Upload.Supported), detail,
            choice => { plan = Plan(choice.Value); return Task.FromResult(true); }, choice => choice.Upload.Supported,
            [
                new(T("Itch.Archive.QueueExternal", "Check and archive external download"), choice => choice.Upload.CanProbeExternal,
                    async (window, choice) =>
                    {
                        try
                        {
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                            var candidate = Plan(choice.Value) with { ExternalDownload = true };
                            if (!await provider.ProbeExternalPackageAsync(gameId, candidate, choice.Value.Platform, timeout.Token))
                                return false;
                            plan = candidate;
                            return true;
                        }
                        catch (ItchException exception) { error.Text = ItchIntegrationViewModel.TextFor(exception.Failure); }
                        catch (OperationCanceledException) { error.Text = ItchIntegrationViewModel.TextFor(ItchFailure.Offline); }
                        return false;
                    }),
                new(T("Itch.Archive.Local", "Archive a local package…"), choice => choice.Upload.CanUseLocalPackage,
                    async (window, choice) =>
                    {
                        var local = await ChooseLocalPackageAsync(window, title, game.StoreGameId, choice.Value,
                            Workspace.Settings.PreferPortableLaunchPaths, message => error.Text = message, archiveOnly: true);
                        if (local == null)
                            return false;
                        plan = Plan(choice.Value) with { LocalSource = local };
                        return true;
                    })
            ]);
        if (selected == null || plan == null || snapshot.Value.Revision != provider.AccountRevision)
            return false;
        var platform = selected.Value.Platform;
        var key = FormattableString.Invariant($"itch_archive_{gameId}_{plan.UploadId}_{plan.BuildId ?? 0}_{platform}");
        if (downloads.Enqueue(key, DownloadStore.Itch, DownloadKind.OfflineInstaller, platform: platform, storeGameId: game.StoreGameId, itch: plan))
            return true;
        await ShowInfoDialog(owner, T("Itch.Archive.QueueUnavailable", "The archive order could not be queued. Check for an existing order in the Download Manager."));
        return false;
    }

    internal async Task<DownloadOutcome> ExecuteArchiveAsync(DownloadExecution execution, CancellationToken ct)
    {
        var job = execution.Job;
        var operation = new ItchInstallation(AppPaths.DataRoot, job);
        try
        {
            var volume = await Task.Run(() => new ItchArchiveStore(AppPaths.DataRoot).Open(job.Itch!.Archive!.Target, execution.Settings), ct);
            var work = await Task.Run(() => operation.OpenWorkAsync(volume, ct), ct);
            var result = await PreparePackageAsync(operation, work, execution, ct);
            using var input = result.Input;
            return new(DownloadState.Completed, ResolvedRevision: result.Package.Sha256);
        }
        catch (ItchException exception)
        {
            return ArchiveOutcome(exception.Failure) ?? new DownloadOutcome(DownloadState.Failed, exception.Failure switch
            {
                ItchFailure.AccountChanged or ItchFailure.SignedOut => DownloadReason.ItchAccountChanged,
                ItchFailure.InvalidCredentials => DownloadReason.SignIn,
                ItchFailure.Forbidden or ItchFailure.DownloadDenied => DownloadReason.ItchDownloadDenied,
                ItchFailure.Offline => DownloadReason.NetworkFailure,
                ItchFailure.InsufficientDownloadSpace => DownloadReason.DownloadSpace,
                ItchFailure.InvalidPackage => DownloadReason.ItchInvalidPackage,
                ItchFailure.LocalSourceUnavailable => DownloadReason.ItchLocalSourceUnavailable,
                ItchFailure.LocalSourceChanged => DownloadReason.ItchLocalSourceChanged,
                ItchFailure.ExternalUnsafeAddress => DownloadReason.ItchExternalUnsafeAddress,
                ItchFailure.ExternalBrowserRequired => DownloadReason.ItchExternalBrowserRequired,
                ItchFailure.ExternalUnsupportedArchive => DownloadReason.ItchExternalUnsupportedArchive,
                _ => DownloadReason.OperationFailed
            });
        }
        catch (InvalidDataException) { return new(DownloadState.Failed, DownloadReason.ItchInvalidPackage); }
        catch (EndOfStreamException) { return new(DownloadState.Failed, DownloadReason.ItchInvalidPackage); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(DownloadState.Failed, DownloadReason.ItchArchiveChanged);
        }
    }

    private static DownloadOutcome? ArchiveOutcome(ItchFailure failure) => failure switch
    {
        ItchFailure.ArchiveMissing => new(DownloadState.WaitingForSpace, DownloadReason.ItchArchiveMissing),
        ItchFailure.ArchiveChanged => new(DownloadState.Failed, DownloadReason.ItchArchiveChanged),
        ItchFailure.ArchiveSpace => new(DownloadState.WaitingForSpace, DownloadReason.ItchArchiveSpace),
        ItchFailure.ArchiveBusy => new(DownloadState.WaitingForSpace, DownloadReason.ItchArchiveBusy),
        ItchFailure.ArchiveAssociationConflict => new(DownloadState.Failed, DownloadReason.ItchArchiveAssociationConflict),
        _ => null
    };

    private static string ArchiveError(DownloadReason reason) => T("Downloads.Reason." + reason, reason.ToString());

    private static string ArchiveOriginText(ItchArchiveOrigin origin) => origin switch
    {
        ItchArchiveOrigin.Classic => T("Itch.Archive.Classic", "Classic itch.io upload"),
        ItchArchiveOrigin.Wharf => T("Itch.Archive.Wharf", "Full Wharf build"),
        ItchArchiveOrigin.External => T("Itch.Archive.External", "External download"),
        _ => T("Itch.Archive.Manual", "Manually associated package")
    };
}
