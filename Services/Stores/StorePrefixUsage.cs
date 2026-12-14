using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores;

internal sealed partial class StorePrefixUsage(string deletionPath, bool separatePrefix, AppSettings settings)
{
    internal sealed record Snapshot(bool PreferPortableLaunchPaths, List<Reference> Items, List<string> CategoryAssets);

    internal sealed record Reference(MediaItem Item, EmulatorConfig? Emulator,
        Dictionary<string, string> Overrides, List<LaunchWrapper>? Wrappers, string? InstallPath,
        string[] Assets, MediaItem Source, bool IsSelected);

    internal sealed record SharedGame(MediaItem Item, string Title, string? InstallPath);

    private readonly string _deletionPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(deletionPath));
    private readonly Dictionary<string, string?> _physicalPaths = new(FileSystemPathIdentity.Comparer);
    private readonly Dictionary<string, LinuxFileSystemHelper.EntryIdentity?> _identities = new(FileSystemPathIdentity.Comparer);
    private readonly LaunchEnvironmentService _environment = new();
    private readonly WinePrefixService _prefixes = new(AppPaths.LibraryRoot, settings);

    internal bool IsUsedByAnotherItem(ObservableCollection<MediaNode> roots, MediaItem excludedItem) =>
        IsUsed(Capture(roots, excludedItem, settings));

    // Capture only effective launch inputs and raw path references. No path is inspected on the UI thread.
    internal static Snapshot Capture(ObservableCollection<MediaNode> roots, MediaItem? excludedItem, AppSettings settings)
    {
        var items = new List<Reference>();
        var categoryAssets = new List<string>();
        var emulatorIds = settings.Emulators.Select(emulator => emulator.Id).ToHashSet(StringComparer.Ordinal);
        var emulatorCopies = new Dictionary<EmulatorConfig, EmulatorConfig>();
        foreach (var root in roots)
            Visit(root, null, null, null);

        return new Snapshot(settings.PreferPortableLaunchPaths, items, categoryAssets);

        void Visit(MediaNode node, string? inheritedEmulator, Dictionary<string, string>? environment,
            List<LaunchWrapper>? wrappers)
        {
            if (node.DefaultEmulatorId is { } id && emulatorIds.Contains(id))
                inheritedEmulator = id;

            var scope = new MediaNode
            {
                DefaultEmulatorId = inheritedEmulator,
                EnvironmentOverrides = node.EnvironmentOverrides ?? environment,
                NativeWrappersOverride = node.NativeWrappersOverride ?? wrappers
            };
            ObservableCollection<MediaNode> scopeRoots = [scope];
            categoryAssets.AddRange(node.Assets.Select(asset => asset.RelativePath));

            foreach (var item in node.Items)
            {
                var emulator = LaunchInheritanceResolver.ResolveEmulator(settings, item, scope, scopeRoots);
                var overrides = LaunchInheritanceResolver.ResolveEnvironmentOverrides(settings, emulator, scope, scopeRoots,
                    item.EnvironmentOverrides, item.RunnerVersionId);
                var activeWrappers = item.MediaType is MediaType.Native or MediaType.Emulator
                    ? LaunchInheritanceResolver.ResolveNativeWrappers(emulator, scope, scopeRoots, item.NativeWrappersOverride)
                        .Select(wrapper => new LaunchWrapper { Path = wrapper.Path, Args = wrapper.Args }).ToList()
                    : null;
                var launchItem = new MediaItem
                {
                    Id = item.Id,
                    Title = item.Title,
                    PrefixPath = item.PrefixPath,
                    MediaType = item.MediaType,
                    LauncherPath = item.LauncherPath,
                    WorkingDirectory = item.WorkingDirectory,
                    Files = item.Files.Select(file => new MediaFileRef
                    {
                        Path = file.Path, Kind = file.Kind, Index = file.Index, Label = file.Label
                    }).ToList()
                };
                items.Add(new Reference(launchItem, CopyEmulator(emulator), overrides, activeWrappers,
                    item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath),
                    item.Assets.Select(asset => asset.RelativePath).ToArray(), item, ReferenceEquals(item, excludedItem)));
            }

            foreach (var child in node.Children)
                Visit(child, inheritedEmulator, scope.EnvironmentOverrides, scope.NativeWrappersOverride);
        }

        EmulatorConfig? CopyEmulator(EmulatorConfig? emulator)
        {
            if (emulator == null)
                return null;
            if (!emulatorCopies.TryGetValue(emulator, out var copy))
            {
                copy = new EmulatorConfig
                {
                    Path = emulator.Path, UsesWinePrefix = emulator.UsesWinePrefix, RunnerType = emulator.RunnerType
                };
                emulatorCopies.Add(emulator, copy);
            }
            return copy;
        }
    }

    internal bool IsUsed(Snapshot snapshot)
    {
        if (snapshot.CategoryAssets.Any(UsesAssetPath))
            return true;

        foreach (var reference in snapshot.Items)
        {
            if (!reference.IsSelected && UsesFiles(reference))
                return true;
            if ((!reference.IsSelected || !separatePrefix) && UsesPrefix(reference))
                return true;
        }

        return false;
    }

    // Per-operation consent covers game entries. Category assets and prefixes remain protected.
    internal IReadOnlyList<SharedGame>? FindSharedInstallGames(Snapshot snapshot)
    {
        if (snapshot.CategoryAssets.Any(UsesAssetPath))
            return null;

        var games = new List<SharedGame>();
        foreach (var reference in snapshot.Items)
        {
            if (UsesPrefix(reference))
                return null;
            if (reference.IsSelected)
                continue;

            var installPath = GetOverlappingInstallPath(reference);
            if (installPath != null || UsesFilesOrAssets(reference))
                games.Add(new SharedGame(reference.Source, reference.Item.Title, installPath));
        }

        return games;
    }

    private bool UsesFiles(Reference reference) => GetOverlappingInstallPath(reference) != null || UsesFilesOrAssets(reference);

    private string? GetOverlappingInstallPath(Reference reference) =>
        StoreInstallPathHelper.TryResolveStoredPath(reference.InstallPath, out var install) &&
        ReferencesDeletionPath(install, overlaps: true) ? Path.TrimEndingDirectorySeparator(install) : null;

    private bool UsesFilesOrAssets(Reference reference) => reference.Assets.Any(UsesAssetPath) ||
        reference.Item.Files.Any(file => ReferencesDeletionPath(file.Kind == MediaFileKind.LibraryRelative
            ? AppPaths.ResolveDataPathInsideRootOrEmpty(file.Path)
            : file.Path));

    private bool UsesAssetPath(string path) => ReferencesDeletionPath(AppPaths.ResolveDataPathInsideRootOrEmpty(path));

    private bool UsesPrefix(Reference reference)
    {
        var (item, emulator, overrides, wrappers, _, _, _, isSelected) = reference;
        // A selected game's prefix root can contain its install directory. Only block deleting the prefix itself.
        var overlaps = !isSelected;
        try
        {
            if (!string.IsNullOrWhiteSpace(item.PrefixPath) &&
                ReferencesDeletionPath(PrefixPathHelper.ResolveAbsolutePrefixPath(item.PrefixPath, AppPaths.LibraryRoot), overlaps))
                return true;

            var launchFile = item.GetPrimaryLaunchPath();
            var wineOverride = WinePrefixService.TryReadPrefixOverride(overrides, "WINEPREFIX", out var wineValue);
            var compatOverride = WinePrefixService.TryReadPrefixOverride(overrides, "STEAM_COMPAT_DATA_PATH", out var compatValue);
            if (wrappers != null)
            {
                foreach (var wrapper in wrappers)
                {
                    if (Path.GetFileName(wrapper.Path) != "env" || string.IsNullOrWhiteSpace(wrapper.Args))
                        continue;
                    foreach (Match assignment in EnvArguments().Matches(wrapper.Args))
                    {
                        var token = assignment.Value;
                        var equals = token.IndexOf('=');
                        if (equals < 0)
                            break; // The command or {file} starts here.
                        var key = token[..equals].TrimStart('"', '\'');
                        if (key is "WINEPREFIX" or "STEAM_COMPAT_DATA_PATH" &&
                            UsesOverride(token[(equals + 1)..].Trim('"', '\''), item, launchFile, overlaps, literal: true))
                            return true;
                    }
                }
            }

            if (item.MediaType == MediaType.Command)
                return wineOverride && UsesOverride(wineValue, item, launchFile, overlaps) ||
                       compatOverride && UsesOverride(compatValue, item, launchFile, overlaps);

            var runtime = LauncherService.GetKnownPrefixRuntime(item, emulator, launchFile);
            if (!wineOverride && !compatOverride && runtime == null && !LauncherService.ShouldManagePrefix(item, emulator))
                return false;

            var startInfo = new ProcessStartInfo();
            var prefix = LauncherService.PrepareNativeOrEmulatorPrefix(startInfo, item, emulator, wrappers, launchFile,
                overrides, _environment, _prefixes, scaffold: false);
            if (prefix != null &&
                (ReferencesDeletionPath(prefix.WindowsPrefix, overlaps) ||
                 ReferencesDeletionPath(prefix.ResolvedWindowsPrefix, overlaps) ||
                 prefix.Runtime != WinePrefixRuntime.Wine && ReferencesDeletionPath(prefix.CompatRoot, overlaps)))
                return true;

            var runtimeUncertain = runtime == null || wrappers is { Count: > 0 };
            var checkBoth = runtimeUncertain || prefix is not { ConflictingOverrides: false };
            return wineOverride && (checkBoth || runtime is WinePrefixRuntime.Wine or WinePrefixRuntime.Umu) &&
                   UsesOverride(startInfo.Environment["WINEPREFIX"], item, launchFile, overlaps, literal: true) ||
                   compatOverride && (runtimeUncertain || runtime == WinePrefixRuntime.Proton ||
                                      runtime == WinePrefixRuntime.Umu && checkBoth) &&
                   UsesOverride(startInfo.Environment["STEAM_COMPAT_DATA_PATH"], item, launchFile, overlaps, literal: true);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // An uninspectable path still blocks when its known location may reach this target.
            return UsesOverride(item.PrefixPath, item, launchFile: null, overlaps) ||
                   (overrides.TryGetValue("WINEPREFIX", out var wine) && UsesOverride(wine, item, null, overlaps)) ||
                   (overrides.TryGetValue("STEAM_COMPAT_DATA_PATH", out var compat) && UsesOverride(compat, item, null, overlaps));
        }
    }

    private bool UsesOverride(string? value, MediaItem item, string? launchFile, bool overlaps, bool literal = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var path = literal ? value : EnvironmentPathHelper.NormalizeDataRootPathIfNeeded("WINEPREFIX", value);
        if (Path.IsPathFullyQualified(path))
            return ReferencesDeletionPath(path, overlaps);

        var workingDirectory = !string.IsNullOrWhiteSpace(item.WorkingDirectory)
            ? Path.IsPathFullyQualified(item.WorkingDirectory) ? item.WorkingDirectory
                : AppPaths.ResolveDataPathInsideRootOrEmpty(item.WorkingDirectory)
            : Path.IsPathFullyQualified(launchFile ?? string.Empty) ? Path.GetDirectoryName(launchFile) : null;
        return !string.IsNullOrEmpty(workingDirectory) &&
               ReferencesDeletionPath(Path.Combine(workingDirectory, path), overlaps);
    }

    private bool ReferencesDeletionPath(string? path, bool overlaps = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;

        try
        {
            var logical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Matches(_deletionPath, logical))
                return true;

            var physical = ResolvePhysical(logical);
            var physicalTarget = ResolvePhysical(_deletionPath);
            return physical != null && Matches(_deletionPath, physical) ||
                   physicalTarget != null && (Matches(physicalTarget, logical) ||
                                              physical != null && Matches(physicalTarget, physical)) ||
                   OperatingSystem.IsLinux() &&
                   (ContainsSameDirectory(physicalTarget ?? _deletionPath, physical ?? logical) ||
                    overlaps && ContainsSameDirectory(physical ?? logical, physicalTarget ?? _deletionPath));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }

        bool Matches(string root, string reference) =>
            StoreMutationSafety.Contains(root, reference) ||
            overlaps && StoreMutationSafety.Contains(reference, root);
    }

    private bool ContainsSameDirectory(string root, string reference)
    {
        // A bind mount can expose the same object under a path without any symbolic links.
        if (GetIdentity(root) is not { IsDirectory: true } target)
            return false;
        for (string? path = reference; path != null; path = Path.GetDirectoryName(path))
        {
            if (GetIdentity(path) is { IsDirectory: true } candidate &&
                target.Inode == candidate.Inode && target.DeviceMajor == candidate.DeviceMajor &&
                target.DeviceMinor == candidate.DeviceMinor)
                return true;
        }
        return false;
    }

    private LinuxFileSystemHelper.EntryIdentity? GetIdentity(string path)
    {
        if (_identities.TryGetValue(path, out var identity))
            return identity;
        try { identity = LinuxFileSystemHelper.ReadEntryIdentity(path); }
        catch (IOException) { identity = null; }
        _identities.Add(path, identity);
        return identity;
    }

    private string? ResolvePhysical(string path)
    {
        if (!_physicalPaths.TryGetValue(path, out var physical))
        {
            // Keep the intended destination of a broken link when it is still known.
            physical = WinePrefixService.ResolvePrefixReferencePath(path, includeBroken: true);
            _physicalPaths.Add(path, physical);
        }
        return physical;
    }

    // Only literal argv tokens for env assignments. This does not interpret shell syntax.
    [GeneratedRegex("""(?:[^\s"']+|"[^"]*"|'[^']*')+""")]
    private static partial Regex EnvArguments();
}
