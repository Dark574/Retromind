using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Views;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private static void RecordLocalArchiveDlc(MediaItem item, GogPreparedInstallComponent part, StoreInstallationReceipt completion,
        bool standalone) =>
        item.GogDlcInstallations = [.. (item.GogDlcInstallations ?? []).Where(state => state.ProductId != part.Product), new()
        {
            ProductId = part.Product, Title = part.Title ?? part.Product, Platform = part.Platform,
            InstalledVersion = part.ArchiveVersion, InstalledLocalRevision = part.Revision, InstallationReceipt = completion.Token,
            LocalInstallPathHash = standalone ? completion.PathHash : null
        }];

    private sealed record ArchiveDlcPreparation(GogPreparedInstallComponent Component, string Scope, string Language);

    private async Task<ArchiveDlcPreparation?> ConfigureStandaloneArchiveDlcAsync(Window owner, LocalMediaSetupViewModel setup,
        GogArchiveLocalInstaller addon, MediaItem item)
    {
        var installedRevision = (StoreInstallationReceipt.ReadLocalArchive(item) ?? StoreInstallationReceipt.Read(item))?.Revision;
        var language = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage);
        if (string.IsNullOrEmpty(language) && installedRevision != null &&
            addon.ParentGenerations.Where(parent => parent.Platform == addon.Receipt.Platform && parent.PackageRevision == installedRevision)
                .Select(parent => GogInstallerFingerprint.NormalizeLanguage(parent.Language)).Distinct(StringComparer.Ordinal).ToArray()
            is [var archivedLanguage])
            language = archivedLanguage;
        if (!GogArchiveDlcChoice.MatchesLanguage(language, addon.Receipt))
        {
            await ShowInfoDialog(owner, Get("ArchiveDlcInstalledLanguage",
                "Retromind needs a matching installed game language or a confirmed language-neutral add-on."));
            return null;
        }

        var matches = _downloads.CompletedManagedGogPlans().Where(plan => plan.IsApplied &&
                plan.Base.Product == addon.BaseProductId && plan.Base.Revision == installedRevision)
            .SelectMany(plan => plan.Dlcs ?? []).Where(part => GogArchiveDlcChoice.Matches(part, addon.Receipt)).ToArray();
        var requires = matches.SelectMany(part => part.Requires ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var scope = StandaloneDlcScope(item);
        var component = GogArchiveManifestStore.CaptureLocalArchiveComponent(addon.Receipt, addon.Title, addon.Version);
        var previous = (item.GogDlcInstallations ?? []).Where(state => state.ProductId == component.Product).Take(2).ToArray();
        if (previous.Length > 1)
        {
            await ShowInfoDialog(owner, ArchiveInstallConflict().Message);
            return null;
        }
        component = component with { Requires = requires.Length == 0 ? null : requires, Previous = DlcBinding(previous.SingleOrDefault()) };
        if (!StandaloneRequiresMet(item, component))
        {
            await ShowInfoDialog(owner, Get("ArchiveDlcSinglePrerequisites",
                "Install the required add-ons for the selected game first."));
            return null;
        }
        if (matches.Length == 0)
            setup.ConfirmArchiveInstall = dialog => LocalMediaSetupView.ConfirmArchiveCompatibilityAsync(dialog,
                [string.Join(" · ", new[] { addon.Title, addon.Version, addon.Language }.Where(value => !string.IsNullOrEmpty(value)))]);
        return new(component with { ArchiveCompatibilityApproval = GogArchiveDlcChoice.StandaloneBinding(component, scope) },
            scope, GogInstallerFingerprint.NormalizeLanguage(language));
    }

    private void ConfigureArchiveFamily(LocalMediaSetupViewModel setup, GogArchiveLocalInstaller installer, MediaItem? existing)
    {
        if (installer.Family is not { } family ||
            existing != null && !IsArchiveInstallMatch(existing, installer.ProductId))
            return;
        var canClean = existing != null && GogInstallDirectorySafety.HasOwnershipMarker(setup.Destination, existing);
        var installed = ArchiveInstalledDlcs(existing).Where(part => !part.Incomplete).ToDictionary(part => part.ProductId, part =>
            part.InstalledLocalRevision ?? (GogInstallerFingerprint.IsProviderSignature(part.InstalledProviderSignature)
                ? GogInstallerArchive.GetRevision(part.InstalledVersion, part.InstalledProviderSignature) : null),
            StringComparer.Ordinal);
        var selection = new ArchiveDlcSelectionViewModel(family, _downloads.CompletedManagedGogPlans(), installed, canClean);
        if (family.Dlcs.Count > 0 || canClean)
            setup.ArchiveDlcs = selection;
        setup.ConfirmArchiveInstall = async owner =>
        {
            var selected = selection.Rows.Where(row => row.Selected).ToArray();
            var selectedProducts = selected.Select(row => row.Product).ToHashSet(StringComparer.Ordinal);
            var missing = selected.SelectMany(row => row.SelectedVariant!.Requires ?? []).Where(id => !selectedProducts.Contains(id))
                .Distinct(StringComparer.Ordinal).Select(id => selection.Rows.SingleOrDefault(row => row.Product == id)?.Title ?? id).ToArray();
            if (missing.Length != 0)
            {
                await ShowInfoDialog(owner, Get("ArchiveDlcMissingPrerequisites", "Select the required add-ons before installing.") +
                    Environment.NewLine + string.Join(Environment.NewLine, missing));
                return false;
            }

            if (!await selection.ConfirmSelectedAsync(details => LocalMediaSetupView.ConfirmArchiveCompatibilityAsync(owner, details)))
                return false;
            return !selection.Clean || await DesktopDialogs.ShowConfirmAsync(owner,
                Get("ArchiveDlcCleanConfirm",
                    "Clean reinstall permanently removes files from this game folder, including mods. Add-ons listed below are installed now and will not be restored. Continue?"),
                details: [setup.Destination, .. ArchiveInstalledDlcs(existing).Where(part => !part.Incomplete &&
                    !selectedProducts.Contains(part.ProductId)).Select(part => part.Title)], preferCancel: true,
                constrainDetailsWidth: true);
        };
    }

    private async Task<bool> QueueLocalArchiveInstallationAsync(Window owner, LocalMediaSetupViewModel setup, GogArchiveLocalInstaller installer,
        MediaItem? existing, StoreDirectoryDeletionHelper.DirectoryIdentity? existingDirectory, ArchiveDlcPreparation? addon = null)
    {
        var family = installer.Family;
        var targetProduct = addon?.Component.Parent ?? installer.ProductId;
        if (addon == null && (family == null || existing != null && !IsArchiveInstallMatch(existing, targetProduct)))
            return false;
        var selected = setup.ArchiveDlcs?.Rows.Where(row => row.Selected).ToArray() ?? [];
        var clean = setup.ArchiveDlcs?.Clean == true;
        try
        {
            var request = setup.GetInstallRequest();
            var installed = ArchiveInstalledDlcs(existing);

            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Destination));
            var archive = GogArchiveTarget.Capture(family?.Settings ?? _currentSettings.Downloads ?? new());
            if (setup.Category?.Node is not { } category || CaptureImportTarget(category) is not { } target ||
                !IsImportTargetCurrent(target) || !archive.IsConfirmed ||
                !GogArchiveTarget.Capture(_currentSettings.Downloads ?? new()).MatchesLocalArchive(archive) ||
                existing != null && (FindParentNode(RootItems, existing) != category ||
                    !IsArchiveInstallMatch(existing, targetProduct)))
                throw ArchiveInstallConflict();
            var exists = Directory.Exists(path);
            var anchor = StoreDirectoryDeletionHelper.CaptureDirectory(StoreDiskSpaceHelper.GetNearestExistingPath(path));
            if (existingDirectory != null && (existingDirectory != anchor || !exists) ||
                existing == null && exists && Directory.EnumerateFileSystemEntries(path).Any() ||
                await _gogWorkflow.IsArchiveInstallTargetSharedAsync(path, setup.Draft))
                throw ArchiveInstallConflict();
            if (addon != null && (existing == null || StandaloneDlcScope(existing) != addon.Scope ||
                !StandaloneRequiresMet(existing, addon.Component) || !StandalonePreviousMatches(existing, addon.Component) ||
                GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(existing) &&
                !GogInstallDirectorySafety.HasOwnershipMarker(path, existing)))
                throw ArchiveInstallConflict();
            anchor.Verify();
            var pathKey = existing?.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) ??
                existing?.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalInstallDirectory) ?? StorePath(path);
            if (!StoreInstallPathHelper.TryResolveStoredPath(pathKey, out var savedPath) ||
                !FileSystemPathIdentity.Equals(Path.TrimEndingDirectorySeparator(savedPath), path))
                throw ArchiveInstallConflict();
            var prefixIdentity = addon != null && request.Runner != null
                ? new LocalGameInstaller(AppPaths.LibraryRoot).CaptureExistingPrefix(request.Runner, request.Prefix, request.Environment)
                : null;
            var local = new GogArchiveInstallTarget(category.Id, pathKey, existing != null, StorePath(anchor.Path), ArchiveTargetIdentity(anchor),
                exists, ArchiveEnvironmentBinding(request.Environment), request.Runner, request.Prefix, request.ExpectedWindowsTarget,
                string.IsNullOrWhiteSpace(request.Arguments) ? null : request.Arguments,
                string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : StorePath(request.WorkingDirectory), addon?.Language,
                prefixIdentity);
            var main = addon?.Component ?? GogArchiveManifestStore.CaptureLocalArchiveComponent(family!.Main, setup.Title.Trim(), installer.Version);
            var dlcs = selected.Select(row =>
            {
                var variant = row.SelectedVariant!.Archive;
                var part = GogArchiveManifestStore.CaptureLocalArchiveComponent(variant.Receipt, row.Title, variant.Version);
                return part with { ArchiveCompatibilityApproval = GogArchiveDlcChoice.CompatibilityBinding(main, part),
                    Requires = row.SelectedVariant.Requires,
                    Previous = clean ? null : DlcBinding(installed.SingleOrDefault(state => state.ProductId == part.Product)) };
            }).ToArray();
            var plan = addon != null
                ? new GogPreparedInstallPlan(3, main, Scope: addon.Scope, Target: StoreInstallationReceipt.Hash(local.Path), Local: local)
                : new GogPreparedInstallPlan(2, main, dlcs, ArchiveScope(existing), StoreInstallationReceipt.Hash(local.Path),
                    Clean: clean, Local: local);
            if (!CanStartLocalInstallation() || !_downloads.EnqueueLocalArchiveInstallation(Guid.NewGuid(), setup.Draft.Id, plan, archive))
                await ShowInfoDialog(owner, Get("ArchiveDlcQueueFailed",
                    "The local installation could not be saved in the download manager. Check queue space and any active job for this target."));
        }
        catch (Exception ex) when (IsLocalInstallError(ex))
        {
            await ShowInfoDialog(owner, ex.Message);
        }
        return true;
    }

    private async Task<DownloadOutcome> ExecuteLocalArchiveInstallAsync(DownloadExecution execution, CancellationToken ct)
    {
        var job = execution.Job;
        var plan = job.GogPlan!;
        var local = plan.Local!;
        if (!CanStartLocalInstallation())
            return new(DownloadState.WaitingForGame, DownloadReason.GameActive, PayloadReady: true);
        if (CurrentWindow is not { } owner)
            return Repair(DownloadReason.GogRecoveryConflict);
        var categories = LocalCategories(RootItems, "", ParentalControlHelper.IsFilterActive(_currentSettings)).ToArray();
        var assigned = categories.Where(category => category.Node.Id == local.Category).Select(category => category.Node).Take(2).ToArray();
        var matches = categories.SelectMany(category => category.Node.Items).Where(item => item.Id == job.ItemId).Take(2).ToArray();
        if (assigned is not [var node] || CaptureImportTarget(node) is not { } import || !IsImportTargetCurrent(import) ||
            matches.Length > 1 || !StoreInstallPathHelper.TryResolveStoredPath(local.Path, out var target) ||
            !StoreInstallPathHelper.TryResolveStoredPath(local.Anchor, out var anchor))
            return Repair(DownloadReason.GogRecoveryConflict);
        var published = matches.SingleOrDefault();
        var item = published ?? new MediaItem { Id = job.ItemId, Title = plan.Base.Title ?? plan.Base.Product };
        if (published != null && (!IsArchiveInstallMatch(item, plan.TargetProduct) ||
                FindParentNode(RootItems, item) != node || ParentalControlHelper.IsPlaybackBlocked(_currentSettings, item)) ||
            local.Existing && published == null || !local.Existing && published != null &&
                plan.Base.State is GogInstallComponentState.Ready or GogInstallComponentState.Failed)
            return Repair(DownloadReason.GogRecoveryConflict);

        _localInstallActive = true;
        IsLaunchInProgress = true;
        try
        {
            var windows = plan.Base.Platform == "windows";
            var setup = local.Existing ? CreateAdditionalSoftwareSetup(item, node, target, windows) : CreateLocalMediaSetup(node);
            if (setup == null || local.Existing && windows && (setup.Runner != local.Runner ||
                plan.IsStandaloneDlc && setup.Prefix != local.Prefix))
                return Repair(DownloadReason.GogRecoveryConflict);
            if (!local.Existing)
                setup.Runner = local.Runner;
            var environment = setup.GetInstallEnvironment(windows);
            var engine = new LocalGameInstaller(AppPaths.LibraryRoot);
            if (local.EnvironmentBinding != ArchiveEnvironmentBinding(environment) ||
                !await TargetStillBoundAsync() || !ProofsMatch())
                return Repair(DownloadReason.GogRecoveryConflict);
            if (execution.CheckpointGogComponent is not { } checkpoint)
                return Repair(DownloadReason.SavePending);

            if (plan.Decision == GogInstallDecision.Save)
            {
                if (!execution.BeginInstallation())
                    return Repair(DownloadReason.SavePending);
                if (plan.Next is { State: GogInstallComponentState.AppliedPendingSave } saving
                    ? !await SaveComponentAsync(saving) : !await MarkSkippedDlcsAsync())
                    return Repair(DownloadReason.SavePending);
                return plan.IsSettled ? new(DownloadState.Completed, PayloadReady: true) : Repair(DownloadReason.GogInstallationPartial);
            }

            if (plan.Base.State is GogInstallComponentState.Uncertain or GogInstallComponentState.AppliedPendingSave)
                return Repair(DownloadReason.GogInstallationUncertain);
            var retry = plan.Decision == GogInstallDecision.Retry && plan.Next is
                { State: GogInstallComponentState.Failed } failed && failed.Product != plan.Base.Product ? failed : null;
            var order = (retry == null ? plan : plan.WithComponent(retry with { State = GogInstallComponentState.Ready })).ExecutionOrder();
            var needed = plan.Base.IsSatisfied ? order : order.Prepend(plan.Base).ToArray();
            if (needed.Count == 0)
                return plan.IsSettled && execution.BeginInstallation() && await MarkSkippedDlcsAsync()
                    ? new(DownloadState.Completed, PayloadReady: true)
                    : Repair(plan.IsSettled ? DownloadReason.SavePending : DownloadReason.GogDependencyBlocked);
            if (!plan.IsStandaloneDlc && !plan.Base.IsSatisfied && order.Count != plan.Dlcs!.Length)
                return Repair(DownloadReason.GogDependencyBlocked);
            var settings = execution.Settings;
            if (!GogArchiveTarget.Capture(settings).MatchesLocalArchive(job.ArchiveTarget))
                return Repair(DownloadReason.ArchiveVolumeDifferent);
            try
            {
                return await RunLocalProcessAsync(owner, plan.Base.Title ?? plan.Base.Product, async (log, cancel) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancel);
                    var token = linked.Token;
                    using var sources = await _downloads.LocalArchiveSources
                        .OpenLocalArchiveFamilyAsync(settings, plan, needed, token);
                    var request = RequestFor(needed[0], sources);
                    engine.ValidateArchiveDestination(request, sources[needed[0].Product].Lease.Root);
                    if (execution.Settings.GameArchiveRoot is { } common)
                        engine.ValidateArchiveDestination(request, GameArchiveConfiguration.Resolve(common, AppPaths.DataRoot));
                    if (local.Existing && request.ConfirmedDirectory is { } directory)
                        GogLinuxInstallTree.Inspect(directory, token).RequireSingleLinks();
                    if (StoreDiskSpaceHelper.TryGetAvailableBytes(StoreDiskSpaceHelper.GetNearestExistingPath(target), out var free) &&
                        free < StoreDiskSpaceHelper.FreeSpaceReserveBytes + needed.Sum(part => (decimal)part.ArchiveBytes))
                        return Repair(DownloadReason.InstallationSpace);
                    if (!await UiThreadHelper.InvokeAsync(async () => await TargetStillBoundAsync() && ProofsMatch()).Unwrap())
                        return Repair(DownloadReason.GogRecoveryConflict);
                    sources.Verify();
                    token.ThrowIfCancellationRequested();
                    if (!execution.BeginInstallation())
                        return Repair(DownloadReason.InstallInterrupted);
                    if (retry != null && !checkpoint(retry.Product, GogInstallComponentState.Ready))
                        return Repair(DownloadReason.SavePending);
                    if (!await UiThreadHelper.InvokeAsync(MarkSkippedDlcsAsync).Unwrap())
                        return Repair(DownloadReason.SavePending);
                    foreach (var part in needed)
                    {
                        token.ThrowIfCancellationRequested();
                        sources.Verify();
                        if (!await UiThreadHelper.InvokeAsync(async () => await TargetStillBoundAsync() && ProofsMatch() &&
                                (plan.InstallsBase(part) || DlcPreviousMatches(part))).Unwrap())
                            return Repair(DownloadReason.GogRecoveryConflict);
                        var current = RequestFor(part, sources);
                        var clean = plan.InstallsBase(part) && plan.Clean == true && part.Operation == null;
                        var operation = Guid.NewGuid().ToString("N");
                        string? destination = null;
                        var started = false;
                        try
                        {
                            execution.Progress(new(0, null, GogComponent: part.Title ?? part.Product));
                            await engine.RunAsync(current, log, token, sources[part.Product].Lease, directory =>
                            {
                                sources.Verify();
                                destination = ArchiveTargetIdentity(directory);
                                if (!checkpoint(part.Product, GogInstallComponentState.Started,
                                        attempt: new(operation, destination, part.Previous)))
                                    throw ArchiveInstallConflict();
                                started = true;
                                if (clean && !GogInstallerWorkflowService.TryPrepareCleanInstallDirectory(item, directory,
                                        StoreDirectoryDeletionHelper.CaptureDirectory(sources[part.Product].Lease.Root), log, token,
                                        () => { }, out var error))
                                    throw new IOException(error);
                            });
                        }
                        catch (Exception ex) when (IsLocalInstallError(ex) && ex is not GogLocalArchiveSourceException)
                        {
                            log(ex.Message);
                            if (!plan.IsStandaloneDlc || started)
                                checkpoint(part.Product, GogInstallComponentState.Failed, problem: GogInstallProblem.Installer);
                            await UiThreadHelper.InvokeAsync(() => ShowInfoDialog(owner, (part.Title ?? part.Product) + Environment.NewLine + ex.Message));
                            return Repair(DownloadReason.GogInstallationPartial);
                        }
                        var proof = new StoreInstallationReceipt(operation, part.Revision, plan.Target!);
                        if (!checkpoint(part.Product, GogInstallComponentState.AppliedPendingSave, proof))
                            return Repair(DownloadReason.SavePending);
                        var completed = part with { State = GogInstallComponentState.AppliedPendingSave, Completion = proof,
                            Operation = operation, Destination = destination };
                        plan = plan.WithComponent(completed);
                        if (!await UiThreadHelper.InvokeAsync(() => SaveComponentAsync(completed, sources[part.Product].Receipt)).Unwrap())
                            return Repair(DownloadReason.SavePending);
                    }
                    return plan.IsSettled ? new(DownloadState.Completed, PayloadReady: true) : Repair(DownloadReason.GogDependencyBlocked);
                });
            }
            catch (GogLocalArchiveSourceException ex)
            {
                if (plan.Components.SingleOrDefault(part => part.Product == ex.Product) is { } problem)
                {
                    var changed = plan.WithComponent(problem with { Problem = GogInstallProblem.Source });
                    execution.CheckpointGogPlan?.Invoke(changed);
                }
                return Repair(DownloadReason.GogPreparedSourceUnavailable);
            }
            catch (GogArchiveVolumeException ex) { return Repair(ex.Reason); }

            LocalInstallRequest RequestFor(GogPreparedInstallComponent part, LocalArchiveInstallSources sources)
            {
                var source = sources[part.Product].Source;
                var additional = local.Existing || part.Product != plan.Base.Product || plan.Base.Operation != null;
                StoreDirectoryDeletionHelper.DirectoryIdentity? directory = additional
                    ? StoreDirectoryDeletionHelper.CaptureDirectory(target) : null;
                var arguments = ArchiveInstallerArguments(source, target, local.WindowsTarget);
                var working = source.Directory.Path;
                if (part.Product == plan.Base.Product)
                {
                    arguments = local.Arguments ?? arguments;
                    if (local.WorkingDirectory != null && StoreInstallPathHelper.TryResolveStoredPath(local.WorkingDirectory, out var specified))
                        working = specified;
                }
                return new(source, source.Platform, target, arguments, working, local.Runner, local.Prefix,
                    local.WindowsTarget, environment, additional, directory, local.PrefixIdentity);
            }

            async Task<bool> SaveComponentAsync(GogPreparedInstallComponent part, GogArchivePackageReceipt? receipt = null)
            {
                if (part.Completion == null || !await TargetStillBoundAsync())
                    return false;
                var isBase = plan.InstallsBase(part);
                if (isBase && StoreInstallationReceipt.ReadLocalArchive(item)?.Receipt != part.Completion)
                {
                    if (!await RegisterBaseAsync(part, receipt))
                        return false;
                }
                else if (!isBase && ReadDlcProof(part) != part.Completion)
                {
                    if (!DlcPreviousMatches(part))
                        return false;
                    RecordLocalArchiveDlc(item, part, part.Completion, plan.IsStandaloneDlc);
                }

                bool saved;
                if (published == null && isBase)
                {
                    if (!IsImportTargetCurrent(import) || LocalCategories(RootItems, "", false)
                            .SelectMany(category => category.Node.Items).Any(other => other.Id == item.Id))
                        return false;
                    saved = await PublishAddedMediaAsync(owner, import, [item]);
                    published = FindParentNode(RootItems, item) == node ? item : null;
                }
                else
                {
                    if (FindParentNode(RootItems, item) != node)
                        return false;
                    _libraryTracker.MarkDirty();
                    saved = await _persistence.SaveLibraryAsync();
                }
                if (!saved || published == null ||
                    (isBase ? StoreInstallationReceipt.ReadLocalArchive(item)?.Receipt : ReadDlcProof(part)) != part.Completion ||
                    !checkpoint(part.Product, GogInstallComponentState.Applied, part.Completion))
                    return false;
                plan = plan.WithComponent(part with { State = GogInstallComponentState.Applied, Problem = GogInstallProblem.None });
                return true;
            }

            async Task<bool> RegisterBaseAsync(GogPreparedInstallComponent part, GogArchivePackageReceipt? receipt)
            {
                string? launch = item.GetPrimaryLaunchPath();
                if (!local.Existing || launch == null || !StoreMutationSafety.Contains(target, launch) || !File.Exists(launch))
                {
                    var candidates = await Task.Run(() => LocalGameInstaller.FindLaunchTargets(target,
                        windows ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux, ct), ct);
                    var finish = new LocalInstallFinishViewModel(item.Title, target, candidates, async start =>
                    {
                        if (!StoreMutationSafety.Contains(target, start.Path) || !await TargetStillBoundAsync())
                            return ArchiveInstallConflict().Message;
                        var candidate = new MediaItem { Id = item.Id };
                        PrepareLocalStart(candidate, item.Title, target, local.Runner, local.Prefix, start);
                        return await TestPreparedLocalStartAsync(import, candidate, local.Runner, start);
                    }) { CanStartAfterSave = false };
                    var dialog = new LocalInstallFinishView { DataContext = finish };
                    if (!await dialog.ShowDialog<bool>(owner) || finish.Selected is not { } start ||
                        !StoreMutationSafety.Contains(target, start.Path) || !await TargetStillBoundAsync())
                        return false;
                    PrepareLocalStart(item, item.Title, target, local.Runner, local.Prefix, start);
                }
                var directory = StoreDirectoryDeletionHelper.CaptureDirectory(target);
                if (part.Destination != ArchiveTargetIdentity(directory))
                    return false;
                if (GogInstallDirectorySafety.HasOwnershipMarker(target, item))
                {
                    GogInstallDirectorySafety.WriteMarker(target, item, expected: directory);
                    _gogWorkflow.UpdateInstalledGogFingerprint(item, receipt == null
                        ? new GogInstallerPackage(part.Product, windows ? GogInstallPlatform.Windows : GogInstallPlatform.Linux,
                            item.Title, part.ArchiveVersion ?? "", [])
                        : GogArchiveManifestStore.LocalArchivePackage(receipt), checkedCurrentOffer: false);
                    item.CustomFields.Remove(CustomFieldKeyHelper.StoreInstallationReceipt);
                }
                if (!local.Existing || item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) == null)
                    item.CustomFields[CustomFieldKeyHelper.LocalInstallDirectory] = local.Path;
                item.CustomFields[CustomFieldKeyHelper.LocalArchiveProduct] = "gog:" + part.Product;
                item.CustomFields[CustomFieldKeyHelper.LocalArchiveVersion] = part.ArchiveVersion ?? "";
                item.CustomFields[CustomFieldKeyHelper.LocalArchiveInstallReceipt] =
                    string.Join(':', part.Completion!.Token, part.Revision, part.Platform);
                if (plan.Clean == true)
                    item.GogDlcInstallations = ArchiveInstalledDlcs(item).Select(state => new GogDlcInstallationState
                    { ProductId = state.ProductId, Title = state.Title, Platform = part.Platform, Incomplete = true }).ToList();
                // Custom fields are persisted by the existing library tracker.
                item.CustomFields = new(item.CustomFields, StringComparer.Ordinal);
                return true;
            }

            bool ProofsMatch() => plan.IsStandaloneDlc
                ? plan.Scope == StandaloneDlcScope(item) && StandaloneRequiresMet(item, plan.Base)
                : plan.Base.State == GogInstallComponentState.Applied
                ? StoreInstallationReceipt.ReadLocalArchive(item)?.Receipt == plan.Base.Completion &&
                    plan.Dlcs!.Where(part => part.State == GogInstallComponentState.Applied)
                        .All(part => ReadDlcProof(part) == part.Completion)
                : plan.Base.State == GogInstallComponentState.AppliedPendingSave &&
                    StoreInstallationReceipt.ReadLocalArchive(item)?.Receipt == plan.Base.Completion ||
                    plan.Scope == ArchiveScope(published);

            StoreInstallationReceipt? ReadDlcProof(GogPreparedInstallComponent part) =>
                ArchiveInstalledDlcs(item).SingleOrDefault(state => state.ProductId == part.Product) is { } dlc
                    ? StoreInstallationReceipt.ReadLocalArchiveDlc(item, dlc)?.Receipt : null;

            bool DlcPreviousMatches(GogPreparedInstallComponent part)
            {
                if (plan.IsStandaloneDlc)
                    return StandalonePreviousMatches(item, part);
                var previous = ArchiveInstalledDlcs(item).SingleOrDefault(state => state.ProductId == part.Product);
                return DlcBinding(previous) == part.Previous || plan.Clean == true && previous?.Incomplete == true;
            }

            async Task<bool> MarkSkippedDlcsAsync()
            {
                var ids = (plan.Dlcs ?? []).Where(part => part is { State: GogInstallComponentState.Skipped,
                    Problem: GogInstallProblem.UserSkipped, Operation: not null }).Select(part => part.Product).ToHashSet(StringComparer.Ordinal);
                var old = ArchiveInstalledDlcs(item);
                if (!old.Any(part => ids.Contains(part.ProductId) && !part.Incomplete))
                    return true;
                item.GogDlcInstallations = old.Select(part => ids.Contains(part.ProductId) ? new GogDlcInstallationState
                    { ProductId = part.ProductId, Title = part.Title, Platform = part.Platform, Incomplete = true } : part).ToList();
                _libraryTracker.MarkDirty();
                return await _persistence.SaveLibraryAsync();
            }

            async Task<bool> TargetStillBoundAsync()
            {
                if (!IsImportTargetCurrent(import) || published != null && FindParentNode(RootItems, published) != node ||
                    await _gogWorkflow.IsArchiveInstallTargetSharedAsync(target, item) ||
                    ArchiveTargetIdentity(StoreDirectoryDeletionHelper.CaptureDirectory(anchor)) != local.AnchorIdentity)
                    return false;
                if (plan.IsStandaloneDlc && (!IsArchiveInstallMatch(item, plan.TargetProduct) ||
                    item.GetPrimaryLaunchPath() is not { } launch || !File.Exists(launch) ||
                    ExistingLocalInstallPlatform(item, launch) != (windows ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux) ||
                    !FileSystemPathIdentity.Equals(ExistingLocalInstallDirectory(item, launch), target) ||
                    local.Runner != null && engine.CaptureExistingPrefix(local.Runner, local.Prefix, environment) != local.PrefixIdentity ||
                    GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(item) &&
                    !GogInstallDirectorySafety.HasOwnershipMarker(target, item)))
                    return false;
                if (plan.Base.Destination is { } expected)
                    return ArchiveTargetIdentity(StoreDirectoryDeletionHelper.CaptureDirectory(target)) == expected;
                if (Directory.Exists(target) != local.TargetExists)
                    return false;
                if (local.TargetExists && (!FileSystemPathIdentity.Equals(anchor, target) ||
                    !local.Existing && Directory.EnumerateFileSystemEntries(target).Any()))
                    return false;
                if (local.Existing && (!FileSystemPathIdentity.Equals(ExistingLocalInstallDirectory(item, item.GetPrimaryLaunchPath()), target) ||
                    GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(item) &&
                    !GogInstallDirectorySafety.HasOwnershipMarker(target, item)))
                    return false;
                return true;
            }
        }
        catch (OperationCanceledException) { return Repair(DownloadReason.InstallInterrupted); }
        catch (Exception ex) when (IsLocalInstallError(ex))
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return Repair(DownloadReason.GogRecoveryConflict);
        }
        finally
        {
            _localInstallActive = false;
            IsLaunchInProgress = false;
        }

        static DownloadOutcome Repair(DownloadReason reason) => new(DownloadState.RepairRequired, reason, PayloadReady: true);
    }

    private static string ArchiveTargetIdentity(StoreDirectoryDeletionHelper.DirectoryIdentity directory) =>
        GogArchiveManifestStore.CheckKey(directory.Entry);

    private static string ArchiveEnvironmentBinding(IReadOnlyDictionary<string, string>? environment) =>
        GogArchiveManifestStore.CheckKey(environment?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray() ?? []);

    private static GogDlcInstallationState[] ArchiveInstalledDlcs(MediaItem? item) =>
        item == null ? [] : DesktopGogWorkflow.ReadInstalledDlcs(item).GroupBy(part => part.ProductId, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();

    private static string? DlcBinding(GogDlcInstallationState? part) => part == null ? null : DesktopGogWorkflow.CaptureDlcBinding(part);

    private static bool StandalonePreviousMatches(MediaItem item, GogPreparedInstallComponent part)
    {
        var matches = (item.GogDlcInstallations ?? []).Where(state => state.ProductId == part.Product).Take(2).ToArray();
        return matches.Length <= 1 && DlcBinding(matches.SingleOrDefault()) == part.Previous;
    }

    private static bool StandaloneRequiresMet(MediaItem item, GogPreparedInstallComponent part)
    {
        if (part.Requires is not { Length: > 0 } requirements)
            return true;
        var installed = ArchiveInstalledDlcs(item);
        return requirements.All(id => installed.Any(state =>
            state.ProductId == id && state.Platform == part.Platform && !state.Incomplete));
    }

    private static string StandaloneDlcScope(MediaItem item) => GogArchiveManifestStore.CheckKey(new
    {
        item.Id, Launch = item.GetPrimaryLaunchPath() is { } path ? StorePath(path) : null,
        item.EmulatorId, item.LauncherPath, item.PrefixPath, item.RunnerVersionId,
        Product = GogMediaItemStateHelper.TryGetGameId(item),
        ArchiveProduct = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct),
        ManagedVersion = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion),
        ManagedSignature = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledInstallerSignature),
        ArchiveVersion = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveVersion),
        Language = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage),
        Managed = StoreInstallationReceipt.Read(item)?.Receipt,
        Local = StoreInstallationReceipt.ReadLocalArchive(item)?.Receipt
    });

    private static string ArchiveScope(MediaItem? item) => GogArchiveManifestStore.CheckKey(new
    {
        item?.Id, Launch = item?.GetPrimaryLaunchPath() is { } launch ? StorePath(launch) : null,
        item?.EmulatorId, item?.LauncherPath, item?.PrefixPath, item?.RunnerVersionId,
        Managed = item == null ? null : StoreInstallationReceipt.Read(item)?.Receipt,
        Local = item == null ? null : StoreInstallationReceipt.ReadLocalArchive(item)?.Receipt,
        Dlcs = ArchiveInstalledDlcs(item).OrderBy(part => part.ProductId, StringComparer.Ordinal).Select(DlcBinding).ToArray()
    });

    private static string StorePath(string path) => StoreInstallPathHelper.ToStoredPath(path, preferPortablePath: true);

    private static IOException ArchiveInstallConflict() => new(Get("ArchiveDlcTargetChanged",
        "The installation target or library entry changed. Confirm the target again in the archive."));

    private static string ArchiveInstallerArguments(LocalInstallerSource source, string destination, string? windowsTarget) =>
        source.Platform == LocalInstallPlatform.Windows
            ? "/SP- /NORESTART " + LaunchCommandLineHelper.QuoteIfNeeded("/DIR=" + windowsTarget)
            : (source.RecommendInstall ? "--nox11 -- --i-agree-to-all-licenses --noreadme " : "") +
                "--destination " + LaunchCommandLineHelper.QuoteIfNeeded(destination);
}
