using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Retromind.Services.Stores.Itch;
using Retromind.Views;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private bool _localInstallActive;
    public string InstallAdditionalSoftwareMenuText => Get("AdditionalMenu", "Install additional software…");

    private bool CanStartLocalInstallation() => !_launcherService.IsShuttingDown && !IsLaunchInProgress &&
        !IsMultiSelectModeActive && !HasStoreActivity && !_libraryLoadFailed && !_metadataBackups.RequiresRestart;

    internal static bool IsAdditionalSoftwareTarget(MediaItem? item)
    {
        if (item == null || item.MediaType == MediaType.Command || ShouldOfferInstallForItem(item) ||
            DesktopItchWorkflow.IsUninstallPending(item) || item.GetPrimaryLaunchPath() is not { Length: > 0 } path)
            return false;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return item.CustomFields.ContainsKey(CustomFieldKeyHelper.LocalInstallDirectory) ||
            item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath) ||
            extension == ".exe" || item.MediaType == MediaType.Native && extension is ".sh" or ".run" or "";
    }

    private LocalMediaSetupViewModel CreateLocalMediaSetup(MediaNode target, MediaItem? item = null,
        string? installPath = null, LocalInstallPlatform? platform = null, LocalInstallRunner? runner = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var defaultId = ResolveEffectiveDefaultEmulatorId(target);
        var runners = item != null
            ? runner is null ? [] : new[] { runner } : LocalInstallRunners(target)
                .OrderBy(candidate => defaultId == null || candidate.ProfileId != defaultId).ToArray();
        var categories = item != null ? [new LocalMediaCategory(target, target.Name)] :
            LocalCategories(RootItems, "", ParentalControlHelper.IsFilterActive(_currentSettings)).ToArray();
        return new LocalMediaSetupViewModel(AppPaths.LibraryRoot, categories, target, runners,
            new LocalGameInstaller(AppPaths.LibraryRoot), item, installPath, platform, environment)
        {
            EnvironmentForRunner = (selected, category) =>
            {
                var emulator = _currentSettings.Emulators.FirstOrDefault(profile => profile.Id == selected.ProfileId);
                var overrides = LaunchInheritanceResolver.ResolveEnvironmentOverrides(_currentSettings, emulator, category, RootItems,
                    null, selected.RunnerId, matchNodesById: true);
                if (selected.Runtime == WinePrefixRuntime.Umu && emulator != null)
                    ApplyLocalUmuDataHome(overrides, new MediaItem { MediaType = MediaType.Emulator }, emulator);
                return overrides;
            }
        };
    }

    private static IEnumerable<LocalMediaCategory> LocalCategories(IEnumerable<MediaNode> nodes, string parent, bool parentalFilter)
    {
        foreach (var node in nodes)
        {
            if (parentalFilter && ParentalControlHelper.IsNodeEffectivelyProtected(node))
                continue;
            var name = parent.Length == 0 ? node.Name : parent + " / " + node.Name;
            yield return new(node, name);
            foreach (var child in LocalCategories(node.Children, name, parentalFilter))
                yield return child;
        }
    }

    private IEnumerable<LocalInstallRunner> LocalInstallRunners(MediaNode target)
    {
        yield return new(Get("SystemWine", "System Wine"), WinePrefixRuntime.Wine, EmulatorResolverHelper.ResolveSystemWine());
        foreach (var emulator in _currentSettings.Emulators)
        {
            var runtime = WinePrefixService.RuntimeForExecutable(emulator.Path);
            if (runtime == null)
                continue;
            var environment = LaunchInheritanceResolver.ResolveEnvironmentOverrides(_currentSettings, emulator, target, RootItems,
                null, emulator.DefaultRunnerVersionId, matchNodesById: true);
            yield return new(emulator.Name, runtime.Value, emulator.Path, emulator.Id, emulator.DefaultRunnerVersionId,
                environment.GetValueOrDefault("PROTONPATH"));
        }
        foreach (var runner in _currentSettings.RunnerVersions)
        {
            if (runner.Kind == RunnerVersionKind.Wine)
                yield return new(runner.Name, WinePrefixRuntime.Wine,
                    RunnerVersionPathHelper.ResolveExecutablePath(runner.Kind, runner.Path), RunnerId: runner.Id);
            else if (runner.Kind == RunnerVersionKind.Proton)
                yield return new(runner.Name + " (UMU)", WinePrefixRuntime.Umu, "umu-run",
                    RunnerId: runner.Id, ProtonPath: runner.Path);
        }
    }

    private async Task AddSelectedLocalMediaAsync(Window owner, LocalMediaSetupViewModel setup)
    {
        if (setup.Category is not { } category || CaptureImportTarget(category.Node) is not { } target ||
            !IsImportTargetCurrent(target))
        {
            await ShowImportTargetChangedAsync(owner);
            return;
        }

        if (setup.IsInstalling)
        {
            await InstallSelectedLocalMediaAsync(owner, target, setup);
            return;
        }

        try
        {
            var path = setup.SourceFile;
            if (setup.ShowsCopyOptions)
            {
                var plan = await Task.Run(() => LocalMediaCopy.Plan(path, setup.CopySourceDirectory, setup.Destination,
                    setup.CopyOption!.Scope, setup.CopySelection, CancellationToken.None));
                var details = plan.Entries.Select(entry => entry.RelativePath +
                    (entry.IsDirectory ? Path.DirectorySeparatorChar : "")).ToArray();
                var overview = string.Format(Get("CopyPreview", "{0:N0} files · {1:N0} subfolders · {2}\n\nDestination\n{3}"),
                    plan.FileCount, plan.DirectoryCount, StoreDiskSpaceHelper.FormatByteSize(plan.Bytes), plan.Destination);
                if (!await DesktopDialogs.ShowConfirmAsync(owner, overview, Get("CopyToLibrary", "Copy into the library"),
                        details, preferCancel: true, constrainDetailsWidth: true,
                        detailsHeading: Get("CopyContents", "Show files and folders")) || !IsImportTargetCurrent(target))
                    return;

                path = await RunLocalProcessAsync(owner, Get("CopyToLibrary", "Copy into the library"),
                    (_, token) => LocalMediaCopy.CopyAsync(plan, token));
            }

            var item = setup.Draft;
            item.Title = setup.Title.Trim();
            item.MediaType = string.IsNullOrWhiteSpace(ResolveEffectiveDefaultEmulatorId(category.Node)) ? MediaType.Native : MediaType.Emulator;
            SetLocalMediaFile(item, path);
            await PublishAddedMediaAsync(owner, target, [item]);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsLocalInstallError(ex))
        {
            await ShowInfoDialog(owner, ex.Message);
        }
    }

    private async Task InstallSelectedLocalMediaAsync(Window owner, ImportTarget target, LocalMediaSetupViewModel setup)
    {
        LocalInstallFinishViewModel? finish = null;
        bool saved = false;
        using (var access = CanStartLocalInstallation() ? _downloads.TryBeginLocalInstallation(null) : null)
        {
            if (access == null)
            {
                await ShowInfoDialog(owner, Get("Busy", "Wait for the current game or installation to finish."));
                return;
            }

            _localInstallActive = true;
            IsLaunchInProgress = true;
            try
            {
                var request = setup.GetInstallRequest();
                var candidates = await PerformLocalInstallationAsync(owner, setup.Title, request);
                if (!IsImportTargetCurrent(target))
                {
                    await ShowImportTargetChangedAsync(owner);
                    return;
                }
                finish = new LocalInstallFinishViewModel(setup.Title, request.Destination, candidates,
                    candidate => TestLocalStartAsync(target, setup, request, candidate));
                var view = new LocalInstallFinishView { DataContext = finish };
                if (!await view.ShowDialog<bool>(owner) || finish.Selected is not { } start)
                    return;
                var item = PrepareLocalStart(setup, request, start);
                saved = await PublishAddedMediaAsync(owner, target, [item]);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (IsLocalInstallError(ex))
            {
                await ShowInfoDialog(owner, ex.Message);
            }
            finally
            {
                _localInstallActive = false;
                IsLaunchInProgress = false;
            }
        }
        if (saved && finish is { StartAfterSave: true })
            await PlayMediaAsync(setup.Draft);
    }

    private Task InstallAdditionalSoftwareAsync(MediaItem? item) =>
        CurrentWindow is { } owner ? InstallAdditionalSoftwareAsync(owner, item) : Task.CompletedTask;

    private async Task InstallAdditionalSoftwareAsync(Window owner, MediaItem? item, LocalInstallerSource? source = null,
        string? sourceInfo = null, GogArchiveLocalInstaller? archive = null)
    {
        if (!IsAdditionalSoftwareTarget(item) || !CanStartLocalInstallation() ||
            item == null || FindParentNode(RootItems, item) is not { } node ||
            ParentalControlHelper.IsPlaybackBlocked(_currentSettings, item))
            return;

        var launch = item.GetPrimaryLaunchPath()!;
        var destination = ExistingLocalInstallDirectory(item, launch);
        if (destination == null || !Directory.Exists(destination))
        {
            await ShowInfoDialog(owner, Get("GameFolderMissing", "The existing game directory is unavailable."));
            return;
        }
        StoreDirectoryDeletionHelper.DirectoryIdentity confirmedDirectory;
        try { confirmedDirectory = StoreDirectoryDeletionHelper.CaptureDirectory(destination); }
        catch (Exception ex) when (IsLocalInstallError(ex))
        {
            await ShowInfoDialog(owner, ex.Message);
            return;
        }

        var windows = ExistingLocalInstallPlatform(item, launch) == LocalInstallPlatform.Windows;
        var setup = CreateAdditionalSoftwareSetup(item, node, destination, windows);
        if (setup == null)
        {
            await ShowInfoDialog(owner, Get("ExistingPrefixRequired", "Configure the existing Windows runner and prefix in the media editor first."));
            return;
        }
        if (source != null)
            setup.SetArchiveSource(source, item.Title, sourceInfo!);
        if (archive != null)
            ConfigureArchiveFamily(setup, archive, item);
        if (archive is { BaseProductId: not null } addon)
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
                return;
            }
            var confirmed = _downloads.CompletedManagedGogPlans().Any(plan => plan.IsApplied &&
                plan.Base.Product == addon.BaseProductId && plan.Base.Revision == installedRevision &&
                (plan.Dlcs?.Any(part => GogArchiveDlcChoice.Matches(part, addon.Receipt)) ?? false));
            if (!confirmed)
                setup.ConfirmArchiveInstall = dialog => LocalMediaSetupView.ConfirmArchiveCompatibilityAsync(dialog,
                    [string.Join(" · ", new[] { addon.Title, addon.Version, addon.Language }.Where(value => !string.IsNullOrEmpty(value)))]);
        }
        var binding = Binding();
        var view = new LocalMediaSetupView { DataContext = setup };
        if (!await view.OpenAsync(owner, StorageProvider, selectFileImmediately: source == null))
            return;

        if (!ReferenceEquals(FindParentNode(RootItems, item), node) || Binding() != binding)
        {
            await ShowInfoDialog(owner, Get("GameChanged", "The game or its launch configuration changed. Open the installer again."));
            return;
        }
        if (archive != null && await QueueArchiveFamilyAsync(owner, setup, archive, item, confirmedDirectory))
            return;
        using var access = CanStartLocalInstallation() ? _downloads.TryBeginLocalInstallation(item.Id) : null;
        if (access == null)
        {
            await ShowInfoDialog(owner, Get("Busy", "Wait for the current game or installation to finish."));
            return;
        }

        _localInstallActive = true;
        IsLaunchInProgress = true;
        try
        {
            if (archive is { BaseProductId: not null } selectedAddon)
            {
                if (await _gogWorkflow.IsArchiveInstallTargetSharedAsync(destination, item) ||
                    GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(item) &&
                    !GogInstallDirectorySafety.HasOwnershipMarker(destination, item))
                    throw ArchiveInstallConflict();
                if (StoreDiskSpaceHelper.TryGetAvailableBytes(destination, out var free) &&
                    free < StoreDiskSpaceHelper.FreeSpaceReserveBytes + selectedAddon.Receipt.Files.Sum(part => (decimal)part.Size))
                    throw new IOException(Get("ArchiveDlcSingleSpace", "There is not enough free space to install this add-on."));
                await Task.Run(() => GogLinuxInstallTree.Inspect(confirmedDirectory, default).RequireSingleLinks());
                if (!ReferenceEquals(FindParentNode(RootItems, item), node) || Binding() != binding)
                    throw ArchiveInstallConflict();
            }
            await PerformLocalInstallationAsync(owner, item.Title, setup.GetInstallRequest() with { ConfirmedDirectory = confirmedDirectory });
            if (archive is { BaseProductId: not null } installedAddon)
            {
                confirmedDirectory.Verify();
                if (!ReferenceEquals(FindParentNode(RootItems, item), node) || Binding() != binding)
                    throw ArchiveInstallConflict();
                var part = GogArchiveManifestStore.CaptureLocalArchiveComponent(installedAddon.Receipt,
                    installedAddon.Title, installedAddon.Version);
                RecordLocalArchiveDlc(item, part, Guid.NewGuid().ToString("N"));
                _libraryTracker.MarkDirty();
                if (!await _persistence.SaveLibraryAsync())
                {
                    await ShowInfoDialog(owner, Get("ArchiveDlcSingleSaveFailed",
                        "The add-on installer finished, but its result could not be saved to the library."));
                    return;
                }
            }
            await ShowInfoDialog(owner, Get("AdditionalComplete", "The installer finished successfully. The library entry and its launch settings were kept."));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsLocalInstallError(ex))
        {
            await ShowInfoDialog(owner, ex.Message);
        }
        finally
        {
            _localInstallActive = false;
            IsLaunchInProgress = false;
        }

        (string? File, string? LocalDirectory, string? StoreDirectory, string? Launcher, string? Profile, string? Version, string? Prefix) Binding() =>
            (item.GetPrimaryLaunchPath(), item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalInstallDirectory),
                item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath), item.LauncherPath,
                item.EmulatorId, item.RunnerVersionId, item.PrefixPath);
    }

    private LocalMediaSetupViewModel? CreateAdditionalSoftwareSetup(MediaItem item, MediaNode node, string destination, bool windows)
    {
        var emulator = LaunchInheritanceResolver.ResolveEmulator(_currentSettings, item, node, RootItems);
        var env = ResolveEffectiveEnvironmentOverrides(item, emulator, node);
        var executable = item.LauncherPath ?? emulator?.Path;
        LocalInstallRunner? runner = null;
        if (windows)
        {
            var runtime = WinePrefixService.RuntimeForExecutable(executable);
            if (runtime == null || (string.IsNullOrWhiteSpace(item.PrefixPath) &&
                (env == null || !WinePrefixService.TryReadPrefixOverride(env,
                    runtime == WinePrefixRuntime.Proton ? "STEAM_COMPAT_DATA_PATH" : "WINEPREFIX", out _))))
                return null;
            runner = new(emulator?.Name ?? Path.GetFileName(executable) ?? "", runtime.Value, executable, emulator?.Id,
                item.RunnerVersionId ?? emulator?.DefaultRunnerVersionId, env?.GetValueOrDefault("PROTONPATH"));
            if (runtime == WinePrefixRuntime.Umu)
            {
                env ??= new Dictionary<string, string>(StringComparer.Ordinal);
                ApplyLocalUmuDataHome(env, item, emulator);
            }
        }
        return CreateLocalMediaSetup(node, item, destination,
            windows ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux, runner, env);
    }

    private static string? ExistingLocalInstallDirectory(MediaItem item, string? launch)
    {
        var stored = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) ??
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalInstallDirectory);
        return stored == null ? Path.GetDirectoryName(launch) :
            StoreInstallPathHelper.TryResolveStoredPath(stored, out var directory) ? directory : null;
    }

    private static LocalInstallPlatform ExistingLocalInstallPlatform(MediaItem item, string? launch) =>
        launch?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true ||
        string.Equals(item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform), "windows", StringComparison.OrdinalIgnoreCase)
            ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux;

    private Task<IReadOnlyList<ItchLaunchTarget>> PerformLocalInstallationAsync(Window owner, string title, LocalInstallRequest request) =>
        RunLocalProcessAsync(owner, title, async (log, ct) =>
        {
            var engine = new LocalGameInstaller(AppPaths.LibraryRoot);
            await engine.RunAsync(request, log, ct).ConfigureAwait(false);
            return request.AdditionalSoftware ? [] : LocalGameInstaller.FindLaunchTargets(request.Destination, request.Platform, ct);
        });

    private static async Task<T> RunLocalProcessAsync<T>(Window owner, string title,
        Func<Action<string>, CancellationToken, Task<T>> work)
    {
        using var progress = new ProcessLogViewModel(title);
        progress.EnableCancel();
        var window = new ProcessLogView { DataContext = progress };
        window.Show(owner);
        var token = progress.Token;
        try
        {
            return await Task.Run(() => work(line => progress.AppendStreamingLine(LaunchSecretRedactor.RedactArguments(line) ?? ""), token), token);
        }
        finally
        {
            progress.IsRunning = false;
            progress.MarkFinished();
            if (window.IsVisible)
                window.Close();
        }
    }

    private async Task<string?> TestLocalStartAsync(ImportTarget target, LocalMediaSetupViewModel setup,
        LocalInstallRequest request, LocalStartFile choice)
    {
        if (!IsImportTargetCurrent(target))
            return Get("CategoryChanged", "The library category has changed.");
        var item = PrepareLocalStart(setup, request, choice);
        return await TestPreparedLocalStartAsync(target, item, request.Runner, choice);
    }

    private async Task<string?> TestPreparedLocalStartAsync(ImportTarget target, MediaItem item, LocalInstallRunner? selectedRunner,
        LocalStartFile choice)
    {
        var node = target.Chain[^1];
        ApplyEffectiveParentalProtection(node, [item]);
        var profile = LaunchInheritanceResolver.ResolveEmulator(_currentSettings, item, node, RootItems);
        var wrappers = LaunchInheritanceResolver.ResolveNativeWrappers(profile, node, RootItems, item.NativeWrappersOverride, matchNodesById: true);
        var environment = ResolveEffectiveEnvironmentOverrides(item, profile, node);
        if (selectedRunner is { Runtime: WinePrefixRuntime.Umu } runner)
        {
            var startInfo = new ProcessStartInfo { WorkingDirectory = choice.Directory };
            new LaunchEnvironmentService().PrepareNativeOrEmulator(startInfo, item, profile, environment);
            environment ??= new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in LocalUmuEnvironment.Prepare(startInfo, runner.ProtonPath))
                environment[key] = value;
        }
        var result = await _launcherService.LaunchAsync(item, profile, target.Path, wrappers,
            environment, recordStatistics: false);
        return result.IsStarted && result.Outcome != LaunchOutcome.ExitedEarly ? null :
            result.ErrorMessage ?? Get("TestFailed", "The selected file did not start successfully.");
    }

    private static void ApplyLocalUmuDataHome(Dictionary<string, string> overrides, MediaItem item, EmulatorConfig? emulator)
    {
        var startInfo = new ProcessStartInfo();
        new LaunchEnvironmentService().PrepareNativeOrEmulator(startInfo, item, emulator, overrides);
        overrides["XDG_DATA_HOME"] = startInfo.Environment.TryGetValue("XDG_DATA_HOME", out var data) ? data ?? "" : "";
    }

    private MediaItem PrepareLocalStart(LocalMediaSetupViewModel setup, LocalInstallRequest request, LocalStartFile choice) =>
        PrepareLocalStart(setup.Draft, setup.Title, request.Destination, request.Runner, request.Prefix, choice, request.Source.Stamp.Identity);

    private MediaItem PrepareLocalStart(MediaItem item, string title, string destination, LocalInstallRunner? selectedRunner,
        string? prefix, LocalStartFile choice, LinuxFileSystemHelper.EntryIdentity? installer = null)
    {
        var path = Path.GetFullPath(choice.Path);
        var file = StoreDirectoryDeletionHelper.ReadRegularChild(
            StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!), path);
        if (file == null || file == installer)
            throw new IOException(Get("MissingStartFile", "Choose an installed start file instead of the installer."));

        item.Title = title.Trim();
        SetLocalMediaFile(item, path);
        var usePortable = _currentSettings.PreferPortableLaunchPaths;
        item.WorkingDirectory = StoreInstallPathHelper.ToStoredPath(choice.Directory, usePortable);
        var installedFolder = StoreMutationSafety.Contains(destination, path) ? destination : Path.GetDirectoryName(path)!;
        item.CustomFields[CustomFieldKeyHelper.LocalInstallDirectory] = StoreInstallPathHelper.ToStoredPath(installedFolder, usePortable);
        item.MediaType = selectedRunner == null ? MediaType.Native : MediaType.Emulator;
        item.EmulatorId = selectedRunner?.ProfileId;
        if (selectedRunner is { } runner)
        {
            item.PrefixPath = usePortable
                ? PrefixPathHelper.ConvertPathToLibraryRelativeIfInsideLibraryRoot(prefix!, AppPaths.LibraryRoot)
                : PrefixPathHelper.ResolveAbsolutePrefixPath(prefix!, AppPaths.LibraryRoot);
            item.RunnerVersionId = runner.RunnerId;
            item.LauncherPath = runner.Executable;
            if (runner.Runtime == WinePrefixRuntime.Umu)
            {
                item.EnvironmentOverrides["PROTONPATH"] = StoreInstallPathHelper.ToStoredPath(
                    RunnerVersionPathHelper.ResolveConfiguredPath(runner.ProtonPath)!, usePortable);
                item.EnvironmentOverrides["UMU_RUNTIME_UPDATE"] = "0";
                item.EnvironmentOverrides["GAMEID"] = "umu-default";
                item.EnvironmentOverrides["STORE"] = "";
            }
        }
        var fileArgument = selectedRunner == null ? [] : selectedRunner.Runtime == WinePrefixRuntime.Proton
            ? new[] { "run", "{file}" } : new[] { "{file}" };
        item.LauncherArgs = string.Join(' ', fileArgument.Concat(choice.Arguments).Select(LaunchCommandLineHelper.QuoteIfNeeded));
        return item;
    }

    private void SetLocalMediaFile(MediaItem item, string path)
    {
        var relative = "";
        var portable = _currentSettings.PreferPortableLaunchPaths &&
            PortablePathHelper.TryMakeDataRelativeIfInsideDataRoot(path, out relative);
        item.Files = [new MediaFileRef { Path = portable ? relative : path,
            Kind = portable ? MediaFileKind.LibraryRelative : MediaFileKind.Absolute, Index = 1, Label = "Disc 1" }];
    }

    private static bool IsLocalInstallError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception;
}
