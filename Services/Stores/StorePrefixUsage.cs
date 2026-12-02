using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores;

internal sealed class StorePrefixUsage(string deletionPath, bool separatePrefix, AppSettings settings)
{
    private readonly string _deletionPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(deletionPath));
    private readonly LaunchEnvironmentService _environment = new();
    private readonly WinePrefixService _prefixes = new(AppPaths.LibraryRoot, settings);

    internal bool IsUsedByAnotherItem(ObservableCollection<MediaNode> roots, MediaItem excludedItem)
    {
        foreach (var root in roots)
            if (IsUsedInNode(root))
                return true;
        return false;

        bool IsUsedInNode(MediaNode node)
        {
            foreach (var item in node.Items)
                if (!ReferenceEquals(item, excludedItem) && UsesPath(item, node, roots))
                    return true;
            foreach (var child in node.Children)
                if (IsUsedInNode(child))
                    return true;
            return false;
        }
    }

    private bool UsesPath(MediaItem item, MediaNode node, ObservableCollection<MediaNode> roots)
    {
        try
        {
            // Keep explicit stored references, including those retained after uninstall for recovery.
            if (!string.IsNullOrWhiteSpace(item.PrefixPath) &&
                ReferencesDeletionPath(PrefixPathHelper.ResolveAbsolutePrefixPath(item.PrefixPath, AppPaths.LibraryRoot)))
                return true;

            var emulator = LaunchInheritanceResolver.ResolveEmulator(settings, item, node, roots);
            var overrides = LaunchInheritanceResolver.ResolveEnvironmentOverrides(settings, emulator, node, roots,
                item.EnvironmentOverrides, item.RunnerVersionId, matchNodesById: true);
            var wineOverride = WinePrefixService.TryReadPrefixOverride(overrides, "WINEPREFIX", out _);
            var compatOverride = WinePrefixService.TryReadPrefixOverride(overrides, "STEAM_COMPAT_DATA_PATH", out _);
            if (item.MediaType == MediaType.Command)
            {
                if (!wineOverride && !compatOverride)
                    return false;
                var commandInfo = new ProcessStartInfo();
                _environment.PrepareCommand(commandInfo, overrides);
                return ReferencesExplicitEnvironment(commandInfo, wineOverride, compatOverride);
            }

            var launchFile = item.GetPrimaryLaunchPath();
            var runtime = LauncherService.GetKnownPrefixRuntime(item, emulator, launchFile);
            if (!wineOverride && !compatOverride && runtime == null && !LauncherService.ShouldManagePrefix(item, emulator))
                return false;

            var startInfo = new ProcessStartInfo();
            var wrappers = item.MediaType is MediaType.Native or MediaType.Emulator
                ? LaunchInheritanceResolver.ResolveNativeWrappers(emulator, node, roots, item.NativeWrappersOverride,
                    matchNodesById: true)
                : null;
            var prefix = LauncherService.PrepareNativeOrEmulatorPrefix(startInfo, item, emulator, wrappers, launchFile,
                overrides, _environment, _prefixes, scaffold: false);

            if (prefix != null &&
                (MatchesDeletionPath(prefix.WindowsPrefix) ||
                 (prefix.ResolvedWindowsPrefix is { } tree ? MatchesDeletionPath(tree) : separatePrefix) ||
                 prefix.Runtime != WinePrefixRuntime.Wine && ReferencesDeletionPath(prefix.CompatRoot)))
                return true;

            // For a wrapper, an unrecognized runtime or conflicting overrides, inspect both explicit
            // variables. For known Wine, a Steam compatibility path alone does not select a prefix.
            var runtimeUncertain = runtime == null || wrappers is { Count: > 0 };
            var checkBoth = runtimeUncertain || prefix is not { ConflictingOverrides: false };
            return ReferencesExplicitEnvironment(startInfo,
                wineOverride && (checkBoth || runtime is WinePrefixRuntime.Wine or WinePrefixRuntime.Umu),
                compatOverride && (runtimeUncertain || runtime == WinePrefixRuntime.Proton ||
                                   runtime == WinePrefixRuntime.Umu && checkBoth));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return separatePrefix;
        }
    }

    private bool ReferencesExplicitEnvironment(ProcessStartInfo startInfo, bool wineOverride, bool compatOverride) =>
        (wineOverride && ReferencesDeletionPath(startInfo.Environment["WINEPREFIX"])) ||
        (compatOverride && ReferencesDeletionPath(startInfo.Environment["STEAM_COMPAT_DATA_PATH"]));

    private bool ReferencesDeletionPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return separatePrefix;

        if (MatchesDeletionPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
            return true;

        var target = WinePrefixService.ResolvePrefixReferencePath(path);
        return target == null ? separatePrefix : MatchesDeletionPath(target);
    }

    private bool MatchesDeletionPath(string path)
    {
        // A Proton compatibility root and its conventional pfx directory refer to the same prefix.
        if (separatePrefix && FileSystemPathIdentity.Equals(Path.GetFileName(_deletionPath), "pfx") &&
            FileSystemPathIdentity.Equals(Path.GetDirectoryName(_deletionPath), path))
            return true;

        var relative = Path.GetRelativePath(_deletionPath, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
