using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Views;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private async Task InstallOfflinePackageAsync(Window owner, LocalArchiveStore store, LocalArchivePackageKey key)
    {
        if (!CanStartLocalInstallation())
            return;
        try
        {
            var source = await store.PrepareInstallAsync(key, static entry => entry, CancellationToken.None);
            var windows = source.Source.Platform == LocalInstallPlatform.Windows;
            var platform = windows ? "windows" : "linux";
            var categories = LocalCategories(RootItems, "", ParentalControlHelper.IsFilterActive(_currentSettings)).ToArray();
            if (categories.Length == 0)
            {
                await ShowInfoDialog(owner, Get("ArchiveCategoryRequired", "Create a library category before installing from the archive."));
                return;
            }

            var available = categories.SelectMany(category => category.Node.Items.Select(item => (category, item)))
                .Where(pair => IsOfflineArchiveTarget(pair.item, key.Product, source.Source.Platform) &&
                    !ParentalControlHelper.IsPlaybackBlocked(_currentSettings, pair.item))
                .Select(pair => (pair.category, pair.item,
                    path: ExistingLocalInstallDirectory(pair.item, pair.item.GetPrimaryLaunchPath())))
                .Where(pair => Directory.Exists(pair.path)).ToArray();
            MediaItem? existing = null;
            if (available.Length > 0)
            {
                var choices = new List<ItchChoiceDialog.Choice<MediaItem?>>
                {
                    new(null, Get("ArchiveSeparate", "Install as a separate library entry"))
                };
                choices.AddRange(available.OrderBy(pair => pair.item.Title, StringComparer.CurrentCultureIgnoreCase)
                    .Select(pair => new ItchChoiceDialog.Choice<MediaItem?>(pair.item,
                        string.Format(Get("ArchiveExisting", "Use {0} · {1}"), pair.item.Title, pair.category.Name) +
                        Environment.NewLine + pair.path)));
                var linked = source.GameLink is { Key.Kind: LocalArchiveGameKind.Library } association
                    ? choices.Where(choice => choice.Value?.Id == association.Key.Id).Take(2).ToArray() : [];
                var chosen = await ItchChoiceDialog.ChooseAsync(owner,
                    string.Format(Get("ArchiveChooseTarget", "Installation target for {0}"), source.Title), choices,
                    Get("ArchiveContinue", "Continue"), linked.Length == 1 ? linked[0] : null);
                if (chosen == null)
                    return;
                existing = chosen.Value;
            }

            var node = existing == null
                ? categories.FirstOrDefault(category => ReferenceEquals(category.Node, SelectedNode))?.Node ?? categories[0].Node
                : FindParentNode(RootItems, existing) ?? throw ArchiveInstallConflict();
            var setup = existing == null ? CreateLocalMediaSetup(node) :
                CreateAdditionalSoftwareSetup(existing, node,
                    ExistingLocalInstallDirectory(existing, existing.GetPrimaryLaunchPath()) ?? throw ArchiveInstallConflict(), windows);
            if (setup == null)
            {
                await ShowInfoDialog(owner, Get("ExistingPrefixRequired", "Configure the existing Windows runner and prefix in the media editor first."));
                return;
            }
            var boundItem = existing == null ? null : OfflineItemBinding(existing);
            var existingDirectory = existing == null ? (StoreDirectoryDeletionHelper.DirectoryIdentity?)null :
                StoreDirectoryDeletionHelper.CaptureDirectory(setup.Destination);
            setup.SetArchiveSource(source.Source, existing?.Title ?? source.Title,
                string.Join(" · ", source.Title, source.Version ?? GameArchiveStrings.Get("Unknown", "Unknown"),
                    windows ? "Windows" : "Linux"));
            var family = await store.PrepareFamilyAsync(key, CancellationToken.None);
            if (family.Length != 0)
            {
                setup.LocalFamily = new(family);
                setup.ConfirmArchiveInstall = async dialog =>
                {
                    var selected = setup.LocalFamily.Selected;
                    if (selected.Length == 0) return true;
                    return await DesktopDialogs.ShowConfirmAsync(dialog,
                        string.Format(LocalArchiveStrings.Get("FamilyConfirm"), setup.Destination, platform) + "\n" +
                        LocalArchiveStrings.Get("FamilyDependencies"), details: [
                            "1. " + source.Title + " · " + (source.Version ?? GameArchiveStrings.Get("Unknown", "Unknown")),
                            .. selected.Select((step, index) => $"{index + 2}. {step.Name} · {step.Version ?? GameArchiveStrings.Get("Unknown", "Unknown")} · {step.Language ?? GameArchiveStrings.Get("Unknown", "Unknown")}")],
                        preferCancel: true);
                };
            }
            var view = new LocalMediaSetupView { DataContext = setup };
            if (!await view.OpenAsync(owner, StorageProvider, selectFileImmediately: false))
                return;
            var category = setup.Category?.Node;
            if (category == null || CaptureImportTarget(category) is not { } target || !IsImportTargetCurrent(target) ||
                existing != null && (FindParentNode(RootItems, existing) != category || OfflineItemBinding(existing) != boundItem))
                throw ArchiveInstallConflict();

            var request = setup.GetInstallRequest();
            var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Destination));
            var engine = new LocalGameInstaller(AppPaths.LibraryRoot);
            ValidateOfflineDestination(engine, request, store.ArchiveFolder);
            var anchor = StoreDirectoryDeletionHelper.CaptureDirectory(StoreDiskSpaceHelper.GetNearestExistingPath(destination));
            var exists = Directory.Exists(destination);
            if (existingDirectory is { } directory && (anchor != directory || !exists) ||
                existing == null && exists && Directory.EnumerateFileSystemEntries(destination).Any() ||
                await _gogWorkflow.IsArchiveInstallTargetSharedAsync(destination, setup.Draft))
                throw ArchiveInstallConflict();
            var prefix = request.Runner == null ? null : existing != null
                ? engine.CaptureExistingPrefix(request.Runner, request.Prefix, request.Environment)
                : null;
            if (request.Runner is { } runner && existing == null &&
                PrefixPathHelper.FileSystemEntryExists(engine.ResolveCompatibilityRoot(runner, request.Prefix, request.Environment)))
                throw new IOException(LocalArchiveStrings.Get("NewPrefixRequired"));
            var plan = new LocalArchiveInstallPlan(1, source.Package, setup.Title.Trim(), source.Version, category.Id,
                StorePath(destination), StorePath(anchor.Path), ArchiveTargetIdentity(anchor), exists, boundItem,
                request.Runner, request.Prefix, request.ExpectedWindowsTarget, ArchiveEnvironmentBinding(request.Environment),
                string.IsNullOrWhiteSpace(request.Arguments) ? null : request.Arguments,
                string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : StorePath(request.WorkingDirectory), prefix,
                Family: setup.LocalFamily?.Selected is { Length: > 0 } selectedFamily ? selectedFamily : null);
            var id = Guid.NewGuid();
            var item = setup.Draft.Id;
            if (!CanStartLocalInstallation() || !await store.EnrollAsync(source,
                    () => _downloads.EnqueueOfflinePackage(id, item, platform, plan), CancellationToken.None, plan.Family))
                await ShowInfoDialog(owner, LocalArchiveStrings.Get("QueueSaveFailed"));
        }
        catch (OperationCanceledException) { }
        catch (LocalArchiveException ex) { await ShowInfoDialog(owner, LocalArchiveStrings.Message(ex)); }
        catch (Exception ex) when (IsLocalInstallError(ex)) { await ShowInfoDialog(owner, ex.Message); }
    }

    private async Task<DownloadOutcome> ExecuteOfflinePackageAsync(DownloadExecution execution, CancellationToken ct)
    {
        var job = execution.Job;
        var plan = job.LocalArchive!;
        if (plan.Additional || plan is { Phase: LocalArchiveInstallPhase.Applied, NextFamilyStep: not null })
            return await ExecuteAdditionalSoftwareAsync(execution, ct);
        if (!CanStartLocalInstallation())
            return new(DownloadState.WaitingForGame, DownloadReason.GameActive, PayloadReady: true);
        if (CurrentWindow is not { } owner ||
            !StoreInstallPathHelper.TryResolveStoredPath(plan.Target, out var target) ||
            !StoreInstallPathHelper.TryResolveStoredPath(plan.Anchor, out var anchor))
            return Needs(DownloadReason.LocalTargetChanged);
        var categories = LocalCategories(RootItems, "", parentalFilter: false).ToArray();
        var nodes = categories.Where(category => category.Node.Id == plan.Category).Take(2).ToArray();
        var matches = categories.SelectMany(category => category.Node.Items).Where(item => item.Id == job.ItemId).Take(2).ToArray();
        if (nodes is not [var category] || matches.Length > 1 || CaptureImportTarget(category.Node) is not { } import ||
            ParentalControlHelper.IsFilterActive(_currentSettings) && ParentalControlHelper.IsNodeEffectivelyProtected(category.Node))
            return Needs(DownloadReason.LocalTargetChanged);

        var node = category.Node;
        var published = matches.SingleOrDefault();
        var item = published ?? new MediaItem { Id = job.ItemId, Title = plan.Title };
        var platform = job.Platform == "windows" ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux;
        var windows = platform == LocalInstallPlatform.Windows;
        var engine = new LocalGameInstaller(AppPaths.LibraryRoot);
        var receipt = plan.Receipt(job.Id);
        var store = _downloads.CreateLocalArchiveStore();
        _localInstallActive = true;
        IsLaunchInProgress = true;
        try
        {
            if (plan.Existing && published == null || !plan.Existing && published != null && !AlreadyApplied())
                return Needs(DownloadReason.LocalTargetChanged);
            var setup = plan.Existing ? CreateAdditionalSoftwareSetup(item, node, target, windows) : CreateLocalMediaSetup(node);
            if (setup == null || plan.Existing && windows && (setup.Runner != plan.Runner || setup.Prefix != plan.Prefix))
                return Needs(DownloadReason.LocalTargetChanged);
            if (!plan.Existing)
            {
                if (plan.Runner != null && !setup.Runners.Contains(plan.Runner))
                    return Needs(DownloadReason.LocalTargetChanged);
                setup.Runner = plan.Runner;
            }
            var environment = setup.GetInstallEnvironment(windows);
            if (plan.EnvironmentBinding != ArchiveEnvironmentBinding(environment) || !await TargetBoundAsync())
                return Needs(DownloadReason.LocalTargetChanged);

            if (plan.Phase == LocalArchiveInstallPhase.Ready)
            {
                var installed = await RunLocalProcessAsync(owner, plan.Title, async (log, cancel) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, ct);
                    var token = linked.Token;
                    var progress = new OfflineProgress(execution);
                    using var sources = await store.OpenInstallerAsync(plan.Source!, progress, token, operation: job.Id);
                    var working = Path.GetDirectoryName(sources.Source.Path);
                    if (plan.WorkingDirectory != null && !StoreInstallPathHelper.TryResolveStoredPath(plan.WorkingDirectory, out working))
                        throw ArchiveInstallConflict();
                    var directory = plan.Existing ? StoreDirectoryDeletionHelper.CaptureDirectory(target) : (StoreDirectoryDeletionHelper.DirectoryIdentity?)null;
                    var request = new LocalInstallRequest(sources.Source, platform, target, plan.Arguments ?? "", working,
                        plan.Runner, plan.Prefix, plan.WindowsTarget, environment, plan.Existing, directory, plan.PrefixIdentity);
                    ValidateOfflineDestination(engine, request, sources.Root);
                    if (directory is { } existing)
                        GogLinuxInstallTree.Inspect(existing, token).RequireSingleLinks();
                    if (StoreDiskSpaceHelper.TryGetAvailableBytes(StoreDiskSpaceHelper.GetNearestExistingPath(target), out var free) &&
                        free < StoreDiskSpaceHelper.FreeSpaceReserveBytes + (decimal)sources.Bytes)
                        return Needs(DownloadReason.InstallationSpace);
                    if (!await UiThreadHelper.InvokeAsync(TargetBoundAsync).Unwrap())
                        return Needs(DownloadReason.LocalTargetChanged);
                    sources.Verify();
                    token.ThrowIfCancellationRequested();
                    if (!execution.BeginInstallation())
                        return new DownloadOutcome(DownloadState.InstallationPending, DownloadReason.InstallInterrupted, PayloadReady: true);
                    if (!_downloads.CheckpointOfflinePackage(job.Id, LocalArchiveInstallPhase.Started))
                        return Needs(DownloadReason.InstallInterrupted);
                    string? generated = null;
                    await engine.RunAsync(request, log, token, sources, result => generated = ArchiveTargetIdentity(result), new LaunchProcessOwnership(job.Id));
                    if (generated == null)
                        throw ArchiveInstallConflict();
                    var prefixIdentity = plan.Runner == null ? null :
                        engine.CaptureExistingPrefix(plan.Runner, plan.Prefix, environment);
                    if (!_downloads.CheckpointOfflinePackage(job.Id, LocalArchiveInstallPhase.ChooseStart, generated, resultPrefix: prefixIdentity))
                        return Needs(DownloadReason.LocalInstallationUncertain);
                    plan = plan with { Phase = LocalArchiveInstallPhase.ChooseStart, TargetIdentity = generated, PrefixIdentity = prefixIdentity };
                    return new DownloadOutcome(DownloadState.Completed, PayloadReady: true);
                });
                if (installed.State != DownloadState.Completed)
                    return installed;
            }
            else if (!execution.BeginInstallation())
                return new(DownloadState.InstallationPending, DownloadReason.InstallInterrupted, PayloadReady: true);

            if (plan.Phase == LocalArchiveInstallPhase.ChooseStart)
            {
                var launch = published?.GetPrimaryLaunchPath();
                LocalStartFile? chosen = plan.Existing && launch != null && StoreMutationSafety.Contains(target, launch) && File.Exists(launch)
                    ? new(launch, Path.GetDirectoryName(launch)!, [], Path.GetFileName(launch)) : null;
                if (plan.Existing && chosen == null)
                    return Needs(DownloadReason.LocalTargetChanged);
                if (chosen == null)
                {
                    var candidates = await Task.Run(() => LocalGameInstaller.FindLaunchTargets(target, platform, ct), ct);
                    var finish = new LocalInstallFinishViewModel(plan.Title, target, candidates, async start =>
                    {
                        ReadStart(start.Path);
                        if (!await TargetBoundAsync())
                            return LocalArchiveStrings.Get("InstallTargetChanged");
                        var draft = PrepareLocalStart(new MediaItem { Id = job.ItemId }, plan.Title, target, plan.Runner, plan.Prefix, start);
                        return await TestPreparedLocalStartAsync(import, draft, plan.Runner, start);
                    }) { CanStartAfterSave = false };
                    var dialog = new LocalInstallFinishView { DataContext = finish };
                    if (!await dialog.ShowDialog<bool>(owner) || finish.Selected is not { } selected)
                        return Needs(DownloadReason.LocalChooseStartFile);
                    chosen = selected;
                }
                if (!await TargetBoundAsync())
                    return Needs(DownloadReason.LocalTargetChanged);
                var binding = ReadStart(chosen.Path);
                var startPath = Path.GetRelativePath(target, chosen.Path);
                if (!_downloads.CheckpointOfflinePackage(job.Id, LocalArchiveInstallPhase.SavePending, start: startPath, startIdentity: binding))
                    return Needs(DownloadReason.LocalChooseStartFile);
                plan = plan with { Phase = LocalArchiveInstallPhase.SavePending, Start = startPath, StartIdentity = binding };
            }

            if (plan.Phase != LocalArchiveInstallPhase.SavePending || !await TargetBoundAsync())
                return Needs(DownloadReason.LocalTargetChanged);
            var selectedStart = Path.GetFullPath(plan.Start!, target);
            if (!AlreadyApplied() && ReadStart(selectedStart) != plan.StartIdentity)
                return Needs(DownloadReason.LocalTargetChanged);
            if (!AlreadyApplied())
            {
                if (!plan.Existing)
                    PrepareLocalStart(item, plan.Title, target, plan.Runner, plan.Prefix,
                        new(selectedStart, Path.GetDirectoryName(selectedStart)!, [], Path.GetFileName(selectedStart)));
                var fields = new Dictionary<string, string>(item.CustomFields, StringComparer.Ordinal)
                {
                    [CustomFieldKeyHelper.LocalInstallDirectory] = plan.Target,
                    [CustomFieldKeyHelper.LocalArchiveProduct] = LocalArchiveInstallPlan.ProductKey(plan.Source!.Key.Product),
                    [CustomFieldKeyHelper.LocalArchivePackage] = plan.Source!.Key.Package.ToString("N"),
                    [CustomFieldKeyHelper.LocalArchiveInstallReceipt] = string.Join(':', receipt.Token, receipt.Revision, job.Platform)
                };
                if (plan.InstalledVersion == null)
                    fields.Remove(CustomFieldKeyHelper.LocalArchiveVersion);
                else
                    fields[CustomFieldKeyHelper.LocalArchiveVersion] = plan.InstalledVersion;
                item.CustomFields = fields;
                if (published == null)
                    await PublishAddedMediaAsync(owner, import, [item]);
                else
                {
                    _libraryTracker.MarkDirty();
                    await _persistence.SaveLibraryAsync();
                }
            }
            else
                await _persistence.SaveLibraryAsync();

            // The queue acknowledges the exact receipt from the durable library snapshot.
            return Needs(DownloadReason.SavePending);

            string ReadStart(string path)
            {
                if (!StoreMutationSafety.Contains(target, path) || !LocalArchiveManifest.IsPath(Path.GetRelativePath(target, path)))
                    throw ArchiveInstallConflict();
                var root = StoreDirectoryDeletionHelper.CaptureDirectory(target);
                var relative = Path.GetRelativePath(target, path);
                var launch = new ItchLaunchTarget(relative, "", []);
                if (ItchLaunchTarget.InspectFile(launch, root, job.Platform!, out _, out _) == ItchExecutableKind.Unknown)
                    throw ArchiveInstallConflict();
                var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
                using var handle = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
                return handle.ObserveFile(Path.GetFileName(path)) is { } stamp
                    ? GogArchiveManifestStore.CheckKey(stamp) : throw ArchiveInstallConflict();
            }

            bool AlreadyApplied() => StoreInstallationReceipt.ReadLocalArchive(item) is { Store: DownloadStore.Local } proof &&
                proof.Receipt == receipt && proof.ArchiveGeneration == plan.Source!.Key.Package.ToString("N") &&
                proof.StoreGameId == plan.Source!.Key.Product.ToString("N") && proof.Platform == job.Platform;

            async Task<bool> TargetBoundAsync()
            {
                if (!IsImportTargetCurrent(import) || published != null &&
                    (FindParentNode(RootItems, published) != node || ParentalControlHelper.IsPlaybackBlocked(_currentSettings, published)) ||
                    ArchiveTargetIdentity(StoreDirectoryDeletionHelper.CaptureDirectory(anchor)) != plan.AnchorIdentity ||
                    StoreInstallPathSafety.IsDangerousInstallPath(target) || StoreMutationSafety.Contains(store.ArchiveFolder, target) ||
                    StoreMutationSafety.Contains(target, store.ArchiveFolder) ||
                    _downloads.OtherArchiveRoots().Any(root => StoreMutationSafety.Contains(root, target) ||
                        StoreMutationSafety.Contains(target, root)) ||
                    await _gogWorkflow.IsArchiveInstallTargetSharedAsync(target, item))
                    return false;
                if (plan.Existing && (!IsOfflineArchiveTarget(item, plan.Source!.Key.Product, platform) ||
                    !AlreadyApplied() && OfflineItemBinding(item) != plan.ExistingBinding ||
                    !FileSystemPathIdentity.Equals(ExistingLocalInstallDirectory(item, item.GetPrimaryLaunchPath()), target)))
                    return false;
                if (plan.Runner is { } runner && plan.PrefixIdentity is { } prefix &&
                    engine.CaptureExistingPrefix(runner, plan.Prefix, environment) != prefix)
                    return false;
                if (plan.Phase == LocalArchiveInstallPhase.Ready && !plan.Existing && plan.Runner != null &&
                    PrefixPathHelper.FileSystemEntryExists(engine.ResolveCompatibilityRoot(plan.Runner, plan.Prefix, environment)))
                    return false;
                if (plan.TargetIdentity is { } identity)
                    return ArchiveTargetIdentity(StoreDirectoryDeletionHelper.CaptureDirectory(target)) == identity;
                return Directory.Exists(target) == plan.TargetExists &&
                    (!plan.TargetExists || FileSystemPathIdentity.Equals(anchor, target) &&
                        (plan.Existing || !Directory.EnumerateFileSystemEntries(target).Any()));
            }
        }
        catch (OperationCanceledException) { return Needs(DownloadReason.InstallInterrupted); }
        catch (LocalArchiveException ex)
        {
            return Needs(ex.Failure is LocalArchiveFailure.ChangedFile or LocalArchiveFailure.DifferentPackage
                ? DownloadReason.LocalSourceChanged : DownloadReason.LocalSourceUnavailable);
        }
        catch (Exception ex) when (IsLocalInstallError(ex))
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return Needs(DownloadReason.LocalTargetChanged);
        }
        finally
        {
            _localInstallActive = false;
            IsLaunchInProgress = false;
        }

        static DownloadOutcome Needs(DownloadReason reason) => new(DownloadState.RepairRequired, reason, PayloadReady: true);
    }

    private void ValidateOfflineDestination(LocalGameInstaller installer, LocalInstallRequest request, string archiveRoot)
    {
        installer.ValidateArchiveDestination(request, archiveRoot);
        if (_currentSettings.Downloads.GameArchiveRoot is { } common)
            installer.ValidateArchiveDestination(request, GameArchiveConfiguration.Resolve(common, AppPaths.DataRoot));
        foreach (var root in _downloads.OtherArchiveRoots())
            installer.ValidateArchiveDestination(request, root);
    }

    private static bool IsOfflineArchiveTarget(MediaItem item, Guid product, LocalInstallPlatform platform) =>
        StoreProviderBadgeHelper.GetProviderId(item) == null &&
        (item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct) is not { Length: > 0 } key ||
            key == LocalArchiveInstallPlan.ProductKey(product)) &&
        IsAdditionalSoftwareTarget(item) && ExistingLocalInstallPlatform(item, item.GetPrimaryLaunchPath()) == platform;

    private static string OfflineItemBinding(MediaItem item) => GogArchiveManifestStore.CheckKey(new
    {
        item.Id, Launch = item.GetPrimaryLaunchPath() is { } path ? StorePath(path) : null,
        item.EmulatorId, item.LauncherPath, item.RunnerVersionId, item.PrefixPath,
        Product = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct),
        Receipt = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveInstallReceipt),
        Directory = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalInstallDirectory)
    });

    private sealed class OfflineProgress(DownloadExecution execution) : IProgress<LocalArchiveProgress>
    {
        public void Report(LocalArchiveProgress value) => execution.Progress(new(value.Processed, value.Total));
    }
}
