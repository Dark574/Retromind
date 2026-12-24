using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Views;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private sealed record AdditionalContext(MediaItem Item, MediaNode Node, LocalMediaSetupViewModel Setup,
        StoreDirectoryDeletionHelper.DirectoryIdentity Directory, string Binding, string? PrefixIdentity,
        string? RunnerIdentity, string? CompatibilityRoot);

    internal bool CanOfferAdditionalSoftware(MediaItem item)
    {
        if (!IsAdditionalSoftwareTarget(item)) return false;
        try { return CaptureAdditionalContext(item) != null; }
        catch (Exception ex) when (IsLocalInstallError(ex)) { return false; }
    }

    private async Task ChooseAdditionalSoftwareAsync(Window owner, MediaItem? item)
    {
        if (item == null) return;
        try
        {
            var context = RequireAdditionalContext(item);
            var fromArchive = false;
            if (!_currentSettings.Downloads.GameArchiveDisabled)
            {
                var choices = new[]
                {
                    new ItchChoiceDialog.Choice<bool>(true, Get("AdditionalFromArchive", "Select from game archive…")),
                    new ItchChoiceDialog.Choice<bool>(false, Get("AdditionalFromFile", "Select local installer file…"))
                };
                var chosen = await ItchChoiceDialog.ChooseAsync(owner, Get("Additional", "Install additional software"),
                    choices, Get("ArchiveContinue", "Continue"), initial: choices[0]);
                if (chosen == null) return;
                fromArchive = chosen.Value;
            }
            if (fromArchive)
            {
                var store = _downloads.CreateLocalArchiveStore();
                var catalog = await store.CatalogAsync();
                if (catalog == null)
                    throw new IOException(Get("AdditionalNoPackages", "No suitable packages."));
                using var picker = new LocalAdditionalPackagePickerViewModel(store, catalog, item.Title,
                    context.Setup.Platform!.Platform, AssociatedArchiveProduct(item),
                    LocalArchiveGameChoices.InstallationKeys(item, _currentSettings.Downloads, catalog.Manifest.Archive));
                if (!await new LocalAdditionalPackagePickerView { DataContext = picker }.ShowDialog<bool>(owner) ||
                    picker.Selected is not { } package)
                    return;
                await PrepareAdditionalSoftwareAsync(owner, context, store, package.Key, null);
                return;
            }

            var files = await (StorageProvider ?? owner.StorageProvider).OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Get("AdditionalFromFile", "Select local installer file…"),
                AllowMultiple = false
            });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath() ?? throw new IOException(Get("LocalFileRequired", "Choose a file on a local filesystem."));
            if (!SameAdditionalContext(context, RequireAdditionalContext(item)))
                throw new IOException(Get("GameChanged", "The game or its launch configuration changed. Open the installer again."));
            await InstallAdditionalFileAsync(owner, item, path);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsLocalInstallError(ex))
        { await ShowInfoDialog(owner, AdditionalError(ex)); }
    }

    // Shared entry after the native file chooser. A path in the local archive must use
    // its registered package, and provider-controlled sources keep their own workflows.
    internal async Task InstallAdditionalFileAsync(Window owner, MediaItem item, string path)
    {
        try { await PrepareAdditionalFileAsync(owner, RequireAdditionalContext(item), path); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsLocalInstallError(ex))
        { await ShowInfoDialog(owner, AdditionalError(ex)); }
    }

    private Task PrepareAdditionalFileAsync(Window owner, AdditionalContext context, string path)
    {
        var store = _downloads.CreateLocalArchiveStore();
        return PrepareAsync();

        async Task PrepareAsync()
        {
            if (StoreMutationSafety.Contains(store.ArchiveFolder, path))
            {
                var key = await store.FindAdditionalEntryAsync(path);
                await PrepareAdditionalSoftwareAsync(owner, context, store, key, null);
            }
            else
            {
                EnsureExternalAdditionalSource(path);
                using var source = await Task.Run(() => LocalAdditionalSource.Capture(path));
                await PrepareAdditionalSoftwareAsync(owner, context, null, null, source);
            }
        }
    }

    private async Task InstallOfflineAdditionalAsync(Window owner, LocalArchiveStore store, LocalArchivePackageKey key)
    {
        try
        {
            var source = await store.PrepareInstallAsync(key, static entry => entry, CancellationToken.None, additional: true);
            var platform = source.Source.Platform;
            var candidates = LocalCategories(RootItems, "", ParentalControlHelper.IsFilterActive(_currentSettings))
                .SelectMany(category => category.Node.Items.Select(item => (category, item)))
                .Where(pair => IsAdditionalSoftwareTarget(pair.item) && ExistingLocalInstallPlatform(pair.item,
                    pair.item.GetPrimaryLaunchPath()) == platform)
                .Select(pair => pair.item).Where(item => item.GetPrimaryLaunchPath() is { } launch && File.Exists(launch) &&
                    ExistingLocalInstallDirectory(item, launch) is { } directory && Directory.Exists(directory))
                .Select(item => (Item: item, Preferred: source.GameLink is { IsValid: true } link
                    ? LocalArchiveGameChoices.InstallationKeys(item, _currentSettings.Downloads, key.Archive).Contains(link.Key)
                    : source.GameLink == null && AssociatedArchiveProduct(item) == key.Product))
                .OrderBy(candidate => !candidate.Preferred)
                .ThenBy(candidate => candidate.Item.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(candidate => (candidate.Preferred, Choice: new ItchChoiceDialog.Choice<MediaItem>(candidate.Item,
                    candidate.Item.Title + " · " + platform + " · " + InstalledLabel(candidate.Item) + Environment.NewLine +
                    ExistingLocalInstallDirectory(candidate.Item, candidate.Item.GetPrimaryLaunchPath())))).ToArray();
            if (candidates.Length == 0)
                throw new IOException(Get("AdditionalNoTarget", "No installed game has a suitable installation context."));
            var matching = candidates.Where(candidate => candidate.Preferred).Select(candidate => candidate.Choice).Take(2).ToArray();
            var chosen = await ItchChoiceDialog.ChooseAsync(owner,
                string.Format(Get("AdditionalTarget", "Choose the game for {0}"), source.Name), candidates.Select(candidate => candidate.Choice).ToArray(),
                Get("ArchiveContinue", "Continue"), initial: matching.Length == 1 ? matching[0] : null,
                confirmChoice: async choice =>
                {
                    try { RequireAdditionalContext(choice.Value); return true; }
                    catch (Exception ex) when (IsLocalInstallError(ex))
                    {
                        await ShowInfoDialog(owner, AdditionalError(ex));
                        return false;
                    }
                });
            if (chosen != null)
                await PrepareAdditionalSoftwareAsync(owner, RequireAdditionalContext(chosen.Value), store, key, null);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsLocalInstallError(ex))
        { await ShowInfoDialog(owner, AdditionalError(ex)); }
    }

    private async Task PrepareAdditionalSoftwareAsync(Window owner, AdditionalContext context, LocalArchiveStore? archive,
        LocalArchivePackageKey? key, LocalAdditionalSource.Selection? file)
    {
        var source = key != null ? await archive!.PrepareInstallAsync(key, static entry => entry,
            CancellationToken.None, additional: true) : null;
        var installer = source?.Source ?? file!.Source;
        var setup = context.Setup;
        var name = source?.Name ?? Path.GetFileName(installer.Path);
        var info = source == null ? name : string.Join(" · ", source.Title, name,
            source.Version ?? GameArchiveStrings.Get("Unknown", "Unknown"));
        if (installer.Platform != setup.Platform!.Platform)
            throw new IOException(Get("UnsupportedInstaller", "Select an executable installer for the chosen platform."));
        setup.ConfigureAdditionalSource(installer, info + " · " + installer.Platform, source?.Bytes);
        if (!await new LocalMediaSetupView { DataContext = setup }.OpenAsync(owner, StorageProvider, selectFileImmediately: false))
            return;
        var current = RequireAdditionalContext(context.Item);
        if (!SameAdditionalContext(context, current))
            throw new IOException(Get("GameChanged", "The game or its launch configuration changed. Open the installer again."));
        var request = setup.GetInstallRequest();
        await ValidateAdditionalTargetAsync(context, request, archive?.ArchiveFolder);
        if (file != null)
        {
            EnsureExternalAdditionalSource(file.Source.Path);
            file.Verify();
        }
        // Installer arguments are explicitly entered in this dialog. Never persist recognizable credentials.
        if (LaunchSecretRedactor.RedactArguments(request.Arguments) != request.Arguments)
            throw new IOException(Get("AdditionalArguments", "Remove credentials from the installer arguments."));
        var external = file == null ? null : new LocalAdditionalSource(StorePath(file.Source.Path), file.Revision, file.Identities);
        var plan = new LocalArchiveInstallPlan(2, source?.Package, context.Item.Title.Trim(), source?.Version, context.Node.Id,
            StorePath(context.Directory.Path), StorePath(context.Directory.Path), ArchiveTargetIdentity(context.Directory),
            true, context.Binding, request.Runner, request.Prefix, request.ExpectedWindowsTarget,
            ArchiveEnvironmentBinding(request.Environment), string.IsNullOrWhiteSpace(request.Arguments) ? null : request.Arguments,
            null, context.PrefixIdentity, Additional: true, External: external, ComponentName: name,
            RunnerIdentity: context.RunnerIdentity, WorkingCopy: setup.MakeWorkingCopy);
        var id = Guid.NewGuid();
        var platform = installer.Platform == LocalInstallPlatform.Windows ? "windows" : "linux";
        bool Enqueue() => _downloads.EnqueueOfflinePackage(id, context.Item.Id, platform, plan);
        if (!CanStartLocalInstallation() || _downloads.IsPlaying(context.Item.Id) ||
            !(source == null ? Enqueue() : await archive!.EnrollAsync(source, Enqueue, CancellationToken.None)))
            throw new IOException(LocalArchiveStrings.Get("QueueSaveFailed"));
    }

    private async Task<DownloadOutcome> ExecuteAdditionalSoftwareAsync(DownloadExecution execution, CancellationToken ct)
    {
        var job = execution.Job;
        var plan = job.LocalArchive!;
        var family = plan.Additional ? null : plan;
        var step = family?.NextFamilyStep;
        if (!CanStartLocalInstallation())
            return new(DownloadState.WaitingForGame, DownloadReason.GameActive, PayloadReady: true);
        if (CurrentWindow is not { } owner)
            return Needs(DownloadReason.GameUnavailable);
        var item = LocalCategories(RootItems, "", parentalFilter: false).SelectMany(category => category.Node.Items)
            .Where(item => item.Id == job.ItemId).Take(2).ToArray();
        if (item is not [var target] || _downloads.IsPlaying(target.Id))
            return Needs(DownloadReason.GameActive);
        _localInstallActive = true;
        IsLaunchInProgress = true;
        try
        {
            var context = CaptureAdditionalContext(target);
            if (family != null && step != null)
            {
                if (context == null || !FamilyBaseMatches(context) || step.Phase != LocalArchiveInstallPhase.Ready)
                    return Needs(DownloadReason.LocalTargetChanged);
                plan = new LocalArchiveInstallPlan(2, step.Source, family.Title, step.Version, family.Category,
                    family.Target, family.Target, family.TargetIdentity!, true, context.Binding, context.Setup.Runner,
                    context.Setup.ShowsWindows ? context.Setup.Prefix : null, context.Setup.ShowsWindows ? context.Setup.WindowsTarget : null,
                    ArchiveEnvironmentBinding(context.Setup.GetInstallEnvironment(context.Setup.ShowsWindows)), null, null,
                    context.PrefixIdentity, Additional: true, ComponentName: step.Name, RunnerIdentity: context.RunnerIdentity, WorkingCopy: true);
            }
            if (context == null || !MatchesAdditionalPlan(context))
                throw new IOException(Get("GameChanged", "The game or its launch configuration changed. Open the installer again."));
            var originalStart = target.GetPrimaryLaunchPath();
            var store = _downloads.CreateLocalArchiveStore();
            var engine = new LocalGameInstaller(AppPaths.LibraryRoot);
            var outcome = await RunLocalProcessAsync(owner, plan.ComponentName!, async (log, cancel) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, ct);
                var token = linked.Token;
                using var archive = plan.Source == null ? null : await store.OpenInstallerAsync(plan.Source,
                    new OfflineProgress(execution), token, additional: true, operation: job.Id);
                using var external = plan.External == null ? null : OpenExternal(plan.External);
                var source = archive?.Source ?? external!.Source;
                var lease = (LocalInstallerLease?)archive ?? external!;
                var request = new LocalInstallRequest(source, context.Setup.Platform!.Platform, context.Directory.Path,
                    plan.Arguments ?? "", source.Directory.Path, plan.Runner, plan.Prefix, plan.WindowsTarget,
                    context.Setup.GetInstallEnvironment(context.Setup.ShowsWindows), true, context.Directory, plan.PrefixIdentity);
                await UiThreadHelper.InvokeAsync(async () =>
                {
                    if (CaptureAdditionalContext(target) is not { } current || !MatchesAdditionalPlan(current))
                        throw new IOException(Get("GameChanged", "The game or its launch configuration changed. Open the installer again."));
                    await ValidateAdditionalTargetAsync(current, request, archive?.Root);
                });
                token.ThrowIfCancellationRequested();
                lease.Verify();
                if (!execution.BeginInstallation())
                    return new DownloadOutcome(DownloadState.InstallationPending, DownloadReason.InstallInterrupted, PayloadReady: true);
                if (!_downloads.CheckpointOfflinePackage(job.Id, LocalArchiveInstallPhase.Started))
                    return Needs(DownloadReason.InstallInterrupted);

                using var work = plan.WorkingCopy && archive?.IsExtracted != true ? await AdditionalInstallerWork.CopyAsync(job.Id, archive!, token) : null;
                if (work != null)
                    request = request with { Source = work.Source, WorkingDirectory = work.Source.Directory.Path };
                try
                {
                    await engine.RunAsync(request, log, token, lease, ownership: new LaunchProcessOwnership(job.Id));
                }
                catch (LocalInstallerExitException ex)
                {
                    lease.Verify();
                    if (!_downloads.CompleteLocalAdditional(job.Id, DownloadReason.LocalAdditionalFailed, ex.ExitCode))
                        return Needs(DownloadReason.LocalInstallationUncertain);
                    return Needs(DownloadReason.LocalAdditionalFailed);
                }
                var reason = originalStart is { } start && File.Exists(start)
                    ? DownloadReason.None : DownloadReason.LocalAdditionalStartMissing;
                if (!_downloads.CompleteLocalAdditional(job.Id, reason))
                    return Needs(DownloadReason.LocalInstallationUncertain);
                return new DownloadOutcome(DownloadState.Completed, reason, PayloadReady: true);
            });
            if (outcome.State == DownloadState.Completed && (family == null || outcome.Reason == DownloadReason.LocalAdditionalStartMissing ||
                family.Family!.Count(component => component.Phase != LocalArchiveInstallPhase.Applied) == 1))
                await ShowInfoDialog(owner, outcome.Reason == DownloadReason.LocalAdditionalStartMissing
                    ? Get("AdditionalStartMissing", "The installer exited successfully. The original game start file is now missing. Check the game in the media editor.")
                    : Get("AdditionalFinished", "The installer exited successfully. Check the game to confirm the additional software works."));
            else if (outcome.Reason == DownloadReason.LocalAdditionalFailed)
                await ShowInfoDialog(owner, Get("AdditionalPartial", "The installer failed. It may already have changed game files. Review the result before retrying."));
            return outcome;
        }
        catch (OperationCanceledException)
        {
            if (owner.IsVisible && !_launcherService.IsShuttingDown)
                await ShowInfoDialog(owner, Get("AdditionalCancelled", "The installer was stopped. It may already have changed game files."));
            return Needs(DownloadReason.InstallInterrupted);
        }
        catch (Exception ex) when (IsLocalInstallError(ex))
        {
            if (owner.IsVisible && !_launcherService.IsShuttingDown)
                await ShowInfoDialog(owner, AdditionalError(ex));
            return Needs(ex is LocalArchiveException local
                ? local.Failure is LocalArchiveFailure.ChangedFile or LocalArchiveFailure.DifferentPackage
                    ? DownloadReason.LocalSourceChanged : DownloadReason.LocalSourceUnavailable
                : DownloadReason.LocalTargetChanged);
        }
        finally
        {
            _localInstallActive = false;
            IsLaunchInProgress = false;
        }

        bool MatchesAdditionalPlan(AdditionalContext value) =>
            value.Node.Id == plan.Category && value.Binding == plan.ExistingBinding &&
            StorePath(value.Directory.Path) == plan.Target && ArchiveTargetIdentity(value.Directory) == plan.AnchorIdentity &&
            value.Setup.Runner == plan.Runner && (!value.Setup.ShowsWindows || value.Setup.Prefix == plan.Prefix) &&
            value.PrefixIdentity == plan.PrefixIdentity && value.RunnerIdentity == plan.RunnerIdentity &&
            ArchiveEnvironmentBinding(value.Setup.GetInstallEnvironment(value.Setup.ShowsWindows)) == plan.EnvironmentBinding &&
            (family == null || FamilyBaseMatches(value));

        bool FamilyBaseMatches(AdditionalContext value)
        {
            if (family == null || StoreInstallationReceipt.ReadLocalArchive(value.Item) is not { Store: DownloadStore.Local } saved ||
                saved.Receipt != family.Receipt(job.Id) || saved.ArchiveGeneration != family.Source!.Key.Package.ToString("N") ||
                saved.StoreGameId != family.Source.Key.Product.ToString("N") || saved.Platform != job.Platform ||
                value.Node.Id != family.Category || StorePath(value.Directory.Path) != family.Target ||
                ArchiveTargetIdentity(value.Directory) != family.TargetIdentity || value.PrefixIdentity != family.PrefixIdentity)
                return false;
            if (family.Runner == null) return value.Setup.Runner == null;
            return value.Setup.Runner is { } runner && runner.Runtime == family.Runner.Runtime && runner.RunnerId == family.Runner.RunnerId &&
                LocalGameInstaller.ResolveTool(runner.Executable) == LocalGameInstaller.ResolveTool(family.Runner.Executable) &&
                runner.ProtonPath == family.Runner.ProtonPath;
        }

        LocalAdditionalSource.Selection OpenExternal(LocalAdditionalSource reference)
        {
            if (!StoreInstallPathHelper.TryResolveStoredPath(reference.Entry, out var path))
                throw new LocalArchiveException(LocalArchiveFailure.MissingFile, reference.Entry);
            if (!File.Exists(path))
                throw new LocalArchiveException(LocalArchiveFailure.MissingFile, path);
            EnsureExternalAdditionalSource(path);
            LocalAdditionalSource.Selection source;
            try { source = LocalAdditionalSource.Capture(path); }
            catch (Exception ex) when (IsLocalInstallError(ex))
            { throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path, ex); }
            if (source.Revision != reference.Revision)
            {
                source.Dispose();
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
            }
            return source;
        }

        static DownloadOutcome Needs(DownloadReason reason) => new(DownloadState.RepairRequired, reason, PayloadReady: true);
    }

    private AdditionalContext RequireAdditionalContext(MediaItem item)
    {
        if (!CanStartLocalInstallation() || _downloads.IsPlaying(item.Id) || _downloads.IsLocalAdditionalReserved(item.Id))
            throw new IOException(Get("Busy", "Wait for the current game or installation to finish."));
        return CaptureAdditionalContext(item) ?? throw new IOException(Get("AdditionalNoTarget",
            "No installed game has a suitable installation context."));
    }

    private AdditionalContext? CaptureAdditionalContext(MediaItem item)
    {
        if (!IsAdditionalSoftwareTarget(item) || FindParentNode(RootItems, item) is not { } node ||
            ParentalControlHelper.IsPlaybackBlocked(_currentSettings, item) || item.GetPrimaryLaunchPath() is not { } launch ||
            ExistingLocalInstallDirectory(item, launch) is not { } destination || !File.Exists(launch) ||
            StoreInstallPathSafety.IsDangerousInstallPath(destination) || !StoreMutationSafety.Contains(destination, launch))
            return null;

        var platform = ExistingLocalInstallPlatform(item, launch);
        var existing = LocalInstallerSource.Inspect(launch);
        if (existing == null || existing.Platform != platform) return null;
        var emulator = LaunchInheritanceResolver.ResolveEmulator(_currentSettings, item, node, RootItems);
        var overrides = ResolveEffectiveEnvironmentOverrides(item, emulator, node);
        var wrappers = LaunchInheritanceResolver.ResolveNativeWrappers(emulator, node, RootItems, item.NativeWrappersOverride, matchNodesById: true);
        var launchPlan = LaunchPlanBuilder.Build(item, emulator, wrappers, launch);
        var inspection = LaunchWrapperInspection.Inspect(launchPlan, wrappers.Count > 0, Path.GetDirectoryName(launch)!);
        if (inspection.Transparency != LaunchWrapperTransparency.Transparent || inspection.ChangesRunner ||
            inspection.ChangesPrefixContext || inspection.Executable != launchPlan.InnerFileName)
            return null;
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(destination);
        var env = (overrides ?? new Dictionary<string, string>()).Where(pair => IsAdditionalEnvironmentKey(pair.Key))
            .ToDictionary(StringComparer.Ordinal);
        // Keep the effective XDG choices used by the existing environment resolver.
        var preview = new ProcessStartInfo { UseShellExecute = false, WorkingDirectory = directory.Path };
        new LaunchEnvironmentService().PrepareNativeOrEmulator(preview, item, emulator, overrides);
        foreach (var variable in new[] { "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME" })
            if (preview.Environment.TryGetValue(variable, out var value) && value != null)
                env[variable] = value;

        LocalInstallRunner? runner = null;
        string? prefixIdentity = null, runnerIdentity = null, compatRoot = null;
        if (platform == LocalInstallPlatform.Windows)
        {
            var executable = string.IsNullOrWhiteSpace(item.LauncherPath) ? emulator?.Path : item.LauncherPath;
            if (GetRunnerValidationError(item, emulator) is { } runnerError)
                throw new IOException(runnerError);
            if (WinePrefixService.RuntimeForExecutable(executable) is not { } runtime ||
                string.IsNullOrWhiteSpace(item.PrefixPath) &&
                !WinePrefixService.TryReadPrefixOverride(env,
                    runtime == WinePrefixRuntime.Proton ? "STEAM_COMPAT_DATA_PATH" : "WINEPREFIX", out _))
                return null;
            var versionId = string.IsNullOrWhiteSpace(item.RunnerVersionId) ? emulator?.DefaultRunnerVersionId : item.RunnerVersionId;
            var version = RunnerVersionEnvironmentHelper.FindRunnerVersionById(_currentSettings, versionId);
            var runnerName = emulator?.Name ?? Path.GetFileName(executable) ?? "";
            if (!string.IsNullOrWhiteSpace(version?.Name)) runnerName += " · " + version.Name;
            runner = new(runnerName, runtime, executable, emulator?.Id, versionId, env.GetValueOrDefault("PROTONPATH"));
            if (runtime == WinePrefixRuntime.Umu)
                ApplyLocalUmuDataHome(env, item, emulator);
            var engine = new LocalGameInstaller(AppPaths.LibraryRoot);
            var prefix = engine.ResolveAdditionalPrefix(runner, item.PrefixPath, env);
            var actual = LauncherService.PrepareNativeOrEmulatorPrefix(preview, item, emulator, wrappers, launch, overrides,
                new LaunchEnvironmentService(), new WinePrefixService(AppPaths.LibraryRoot, _currentSettings),
                scaffold: false, launchPlan: launchPlan);
            if (actual == null || !actual.CanPrepare || actual.RuntimeUncertain ||
                !FileSystemPathIdentity.Equals(actual.CompatRoot, prefix.CompatRoot) ||
                !FileSystemPathIdentity.Equals(actual.ResolvedWindowsPrefix, prefix.ResolvedWindowsPrefix))
                return null;
            prefixIdentity = engine.CaptureExistingPrefix(runner, item.PrefixPath, env);
            runnerIdentity = GogArchiveManifestStore.CheckKey(new
            {
                Runner = AdditionalRunnerIdentity(runner, version),
                Registry = AdditionalRegistryBinding(prefix.ResolvedWindowsPrefix!)
            });
            compatRoot = prefix.CompatRoot;
        }
        else if (item.MediaType != MediaType.Native || WinePrefixService.RuntimeForExecutable(inspection.Executable) != null ||
                 item.PrefixPath is { Length: > 0 })
            return null;

        var setup = CreateLocalMediaSetup(node, item, directory.Path, platform, runner, env);
        var binding = GogArchiveManifestStore.CheckKey(new
        {
            Item = OfflineItemBinding(item), Provider = StoreProviderBadgeHelper.GetProviderId(item),
            LaunchPath = launch, LaunchStamp = existing.Stamp, item.MediaType,
            item.LauncherArgs, item.WorkingDirectory, item.CustomFields
        });
        return new(item, node, setup, directory, binding, prefixIdentity, runnerIdentity, compatRoot);
    }

    internal static bool IsAdditionalEnvironmentKey(string key)
    {
        if (LaunchSecretRedactor.IsSensitiveName(key)) return false;
        var upper = key.ToUpperInvariant();
        return !upper.StartsWith("RETROMIND_") && !upper.StartsWith("GOG_") && !upper.StartsWith("EPIC_") &&
            upper is not ("STEAMAPPID" or "STEAMGAMEID" or "STEAM_COMPAT_APP_ID" or "GAMEID" or "STORE" or
                "LD_PRELOAD" or "LD_AUDIT" or "BASH_ENV" or "ENV" or "PROMPT_COMMAND" or "PYTHONSTARTUP");
    }

    private static string AdditionalRunnerIdentity(LocalInstallRunner runner, RunnerVersionConfig? version)
    {
        var executable = LocalGameInstaller.ResolveTool(runner.Executable) ??
            throw new IOException(Get("MissingRunner", "Select an installed Windows runner."));
        var proton = runner.Runtime == WinePrefixRuntime.Umu
            ? RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, runner.ProtonPath) ??
                throw new IOException(Get("MissingProton", "Select an installed Proton version.")) : null;
        var versionExecutable = version == null ? null : RunnerVersionPathHelper.ResolveExecutablePath(version.Kind, version.Path) ??
            throw new IOException(Get("MissingRunner", "Select an installed Windows runner."));
        return GogArchiveManifestStore.CheckKey(new { Runner = Observe(executable), Proton = proton == null ? null : Observe(proton),
            Version = versionExecutable == null ? null : Observe(versionExecutable) });

        static object Observe(string executable)
        {
            var path = File.ResolveLinkTarget(executable, returnFinalTarget: true)?.FullName ?? executable;
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
            using var handle = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
            var stamp = handle.ObserveFile(Path.GetFileName(path)) ?? throw new IOException(Get("MissingRunner", "Select an installed Windows runner."));
            return new { Path = path, Stamp = stamp };
        }
    }

    private static string AdditionalRegistryBinding(string path)
    {
        var prefix = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        using var handle = new LinuxFileSystemHelper.DirectoryHandle(prefix.Path, prefix.Entry);
        var system = handle.ObserveFile("system.reg");
        var user = handle.ObserveFile("user.reg");
        if (system == null || user == null)
            throw new IOException(Get("AdditionalPrefixUnavailable", "The existing Windows prefix is missing or incomplete."));
        return GogArchiveManifestStore.CheckKey(new { System = system, User = user });
    }

    private async Task ValidateAdditionalTargetAsync(AdditionalContext context, LocalInstallRequest request, string? archiveRoot)
    {
        var roots = ProtectedAdditionalRoots().Append(archiveRoot).OfType<string>();
        var engine = new LocalGameInstaller(AppPaths.LibraryRoot);
        foreach (var root in roots)
        {
            if (StoreDirectoryDeletionHelper.IsWithinMountedLocation(root, context.Directory.Path) ||
                StoreDirectoryDeletionHelper.IsWithinMountedLocation(context.Directory.Path, root) ||
                context.CompatibilityRoot is { } prefix && (StoreDirectoryDeletionHelper.IsWithinMountedLocation(root, prefix) ||
                    StoreDirectoryDeletionHelper.IsWithinMountedLocation(prefix, root)))
                throw ArchiveInstallConflict();
            engine.ValidateArchiveDestination(request, root, existingMappingOnly: true);
        }
        context.Directory.Verify();
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(context.Directory.Path, includeRoot: false);
        if (await _gogWorkflow.IsArchiveInstallTargetSharedAsync(context.Directory.Path, context.Item))
            throw ArchiveInstallConflict();
        if (context.CompatibilityRoot != null)
        {
            var references = StorePrefixUsage.Capture(RootItems, context.Item, _currentSettings);
            if (await Task.Run(() => new StorePrefixUsage(context.CompatibilityRoot, separatePrefix: true,
                    new AppSettings { PreferPortableLaunchPaths = references.PreferPortableLaunchPaths }).IsUsed(references)))
                throw new IOException(Get("AdditionalSharedPrefix", "The Windows prefix is also used by another game."));
        }
    }

    private IEnumerable<string> ProtectedAdditionalRoots() =>
        _downloads.OtherArchiveRoots().Append(_downloads.CreateLocalArchiveStore().ArchiveFolder)
            .Append(Path.Combine(AppPaths.DataRoot, "State", "Downloads"))
            .Append(Path.Combine(AppPaths.DataRoot, "State", "LocalInstallerWork"));

    private void EnsureExternalAdditionalSource(string path)
    {
        if (ProtectedAdditionalRoots().Any(root => StoreDirectoryDeletionHelper.IsWithinMountedLocation(root, path)))
            throw new IOException(Get("AdditionalProtectedSource",
                "Select a registered local package from the archive. Provider archives and staging use their own installation actions."));
    }

    private static bool SameAdditionalContext(AdditionalContext first, AdditionalContext second) =>
        ReferenceEquals(first.Node, second.Node) && first.Directory == second.Directory && first.Binding == second.Binding &&
        first.RunnerIdentity == second.RunnerIdentity && first.PrefixIdentity == second.PrefixIdentity &&
        ArchiveEnvironmentBinding(first.Setup.GetInstallEnvironment(first.Setup.ShowsWindows)) ==
        ArchiveEnvironmentBinding(second.Setup.GetInstallEnvironment(second.Setup.ShowsWindows));

    private static Guid? AssociatedArchiveProduct(MediaItem item) =>
        item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct) is { } value &&
        value.StartsWith("local:", StringComparison.Ordinal) && Guid.TryParseExact(value[6..], "N", out var product) ? product : null;

    internal static string InstalledLabel(MediaItem item)
    {
        var fields = item.CustomFields;
        if (StoreProviderBadgeHelper.GetProviderId(item) == StoreProviderBadgeHelper.ItchProviderId ||
            string.Equals(item.Source, "itch.io", StringComparison.OrdinalIgnoreCase))
            return GameArchiveStrings.FormatItchVersion(CustomFieldKeyHelper.ItchDisplayVersion(fields),
                fields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchProviderVersion),
                long.TryParse(fields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchBuild), out var build) ? build : null);
        return fields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveVersion) ??
            fields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion) ?? GameArchiveStrings.Get("Unknown", "Unknown");
    }

    private static string AdditionalError(Exception exception) => exception is LocalArchiveException local
        ? LocalArchiveStrings.Message(local) : exception.Message;
}
