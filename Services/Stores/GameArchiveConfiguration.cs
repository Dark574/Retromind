using System;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.LocalArchive;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores;

internal enum GameArchiveConnection { Unconfigured, Legacy, Available, Missing, Different, Invalid, Unsupported, Concurrent }

internal sealed class GameArchiveConfigurationException(GameArchiveConnection connection, Exception? inner = null)
    : IOException(connection.ToString(), inner)
{
    internal GameArchiveConnection Connection { get; } = connection;
}

/// <summary>Resolves the shared path and pins its provider directories to the confirmed medium.</summary>
internal static class GameArchiveConfiguration
{
    private static readonly string[] ProviderFolders =
        [DownloadSettings.GogArchiveFolder, DownloadSettings.ItchArchiveFolder, DownloadSettings.LocalArchiveFolder];

    internal static string Resolve(string path, string dataRoot)
    {
        if (path.Split(Path.DirectorySeparatorChar).Contains("..") || path.Any(char.IsControl) ||
            !StoreInstallPathHelper.TryResolveStoredPath(path, out var resolved, dataRoot))
            throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static bool HasLegacyReference(DownloadSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.GogArchiveDirectory) || settings.GogArchiveIdentity != null ||
        !string.IsNullOrWhiteSpace(settings.ItchArchiveDirectory) || settings.ItchArchiveIdentity != null ||
        settings.LocalArchiveIdentity != null;

    private static bool HasLegacyEntries(string dataRoot) =>
        ReadEntryIdentity(Path.Combine(dataRoot, "GogOfflineInstallers")) != null ||
        ReadEntryIdentity(Path.Combine(dataRoot, LocalArchiveStore.ProfileBindingName)) != null;

    // Only the transition reads the old locations. A confirmed root is never replaced implicitly.
    internal static bool HasLegacyArchive(DownloadSettings settings, string dataRoot) =>
        settings.GameArchiveRoot == null && (settings.KeepGogInstallers ||
            HasLegacyReference(settings) || HasLegacyEntries(dataRoot));

    // Visibility represents configured storage, even if its medium is disconnected.
    // Profiles without saved references may still have the two historical local entries.
    internal static bool IsConfigured(DownloadSettings settings, string dataRoot)
    {
        if (settings.GameArchiveRoot != null || HasLegacyReference(settings))
            return true;
        try { return OperatingSystem.IsLinux() && HasLegacyEntries(dataRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return false; }
    }

    internal static GameArchiveConnection Observe(DownloadSettings settings, string dataRoot)
    {
        try
        {
            if (settings.GameArchiveRoot == null)
                return HasLegacyArchive(settings, dataRoot) ? GameArchiveConnection.Legacy : GameArchiveConnection.Unconfigured;
            Validate(settings, dataRoot);
            return GameArchiveConnection.Available;
        }
        catch (GameArchiveConfigurationException ex) { return ex.Connection; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return GameArchiveConnection.Invalid; }
    }

    internal static void Validate(DownloadSettings settings, string dataRoot, string? provider = null)
    {
        if (settings.GameArchiveRoot == null)
            return;
        using var root = OpenConfirmedRoot(settings, dataRoot);
        if (provider != null)
            CheckChild(root, provider, required: true);
        else
            foreach (var name in ProviderFolders)
                CheckChild(root, name, required: true);
    }

    internal static void ValidateRoot(DownloadSettings settings, string dataRoot)
    {
        using var root = OpenConfirmedRoot(settings, dataRoot);
    }

    private static DirectoryHandle OpenConfirmedRoot(DownloadSettings settings, string dataRoot)
    {
        var path = Resolve(settings.GameArchiveRoot ?? throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid), dataRoot);
        if (settings.GameArchivePosition is not { Length: > 0 } position)
            throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
        var entry = ReadEntryIdentity(path);
        if (entry == null)
            throw new GameArchiveConfigurationException(GameArchiveConnection.Missing);
        if (!entry.Value.IsDirectory || StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path))
            throw new GameArchiveConfigurationException(GameArchiveConnection.Different);
        var root = new DirectoryHandle(path, entry.Value);
        try
        {
            if (Position(root) != position)
            {
                var boundary = path;
                if (settings.GameArchiveMountDepth is >= 0 and <= 1024)
                    for (var depth = 0; depth < settings.GameArchiveMountDepth && Path.GetDirectoryName(boundary) is { } parent; depth++)
                        boundary = parent;
                var missing = settings.GameArchiveMountDepth >= 0 && Path.GetDirectoryName(boundary) is { } outside &&
                    ReadEntryIdentity(boundary)?.MountId == ReadEntryIdentity(outside)?.MountId;
                throw new GameArchiveConfigurationException(missing ? GameArchiveConnection.Missing : GameArchiveConnection.Different);
            }
            return root;
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    // Capture the existing ancestor before the confirmation prompt so a drive
    // disappearing while that prompt is shown cannot redirect directory creation.
    internal static StoreDirectoryDeletionHelper.DirectoryIdentity CaptureSetupAnchor(string selected, string dataRoot)
    {
        var path = Resolve(selected, dataRoot);
        ValidateLocation(path, dataRoot);
        var parent = ExistingAncestor(path);
        return StoreDirectoryDeletionHelper.CaptureDirectory(parent);
    }

    internal static DownloadSettings Confirm(DownloadSettings settings, string selected, string dataRoot, bool portable,
        CancellationToken ct = default, StoreDirectoryDeletionHelper.DirectoryIdentity? expectedAnchor = null)
    {
        var path = Resolve(selected, dataRoot);
        expectedAnchor?.Verify();
        if (settings.GameArchiveRoot != null)
        {
            if (!FileSystemPathIdentity.Equals(path, Resolve(settings.GameArchiveRoot, dataRoot)))
            {
                // A new path may identify the original directory, but never a copy or a
                // replacement. Only an independently matching persistent/live position
                // permits relocation. The old path must no longer identify an available archive.
                if (Observe(settings, dataRoot) is not (GameArchiveConnection.Missing or GameArchiveConnection.Different) ||
                    ReadEntryIdentity(path) == null)
                    throw new GameArchiveConfigurationException(GameArchiveConnection.Different);
                ValidateLocation(path, dataRoot);
                ct.ThrowIfCancellationRequested();
                var existing = StoreDirectoryDeletionHelper.CaptureDirectory(path);
                using var observed = new DirectoryHandle(path, existing.Entry);
                if (Position(observed) != settings.GameArchivePosition)
                    throw new GameArchiveConfigurationException(GameArchiveConnection.Different);
                var rebound = settings.ProtectExistingInstallers().ProtectItchPackages() with
                {
                    GameArchiveRoot = StoreInstallPathHelper.ToStoredPath(path, portable || !Path.IsPathRooted(selected), dataRoot),
                    GameArchiveMountDepth = GogArchiveVolume.MountBoundaryDepth(existing)
                };
                ValidateExistingProviders(rebound, path, dataRoot);
                expectedAnchor?.Verify();
                existing.Verify();
                ct.ThrowIfCancellationRequested();
                return rebound;
            }
            try { Validate(settings, dataRoot); return settings; }
            catch (GameArchiveConfigurationException ex) when (ex.Connection == GameArchiveConnection.Different &&
                settings.GameArchivePosition?.StartsWith("M", StringComparison.Ordinal) == true)
            {
                // On an unprovable remount only the user's explicit confirmation can establish
                // a new live binding. Every existing marker and the prior position must match.
                ct.ThrowIfCancellationRequested();
                var existing = StoreDirectoryDeletionHelper.CaptureDirectory(path);
                using var observed = new DirectoryHandle(path, existing.Entry);
                var position = Position(observed);
                if (!position.StartsWith("M", StringComparison.Ordinal) ||
                    !position.Split(':').TakeLast(2).SequenceEqual(settings.GameArchivePosition.Split(':').TakeLast(2)))
                    throw;
                var rebound = settings.ProtectExistingInstallers().ProtectItchPackages() with
                {
                    GameArchivePosition = position, GameArchiveMountDepth = GogArchiveVolume.MountBoundaryDepth(existing)
                };
                ValidateExistingProviders(rebound, path, dataRoot);
                existing.Verify();
                return rebound with { ArchiveRemovalLimited = !ProbeNoReplace(observed) };
            }
        }
        if (HasLegacyArchive(settings, dataRoot))
            throw new GameArchiveConfigurationException(GameArchiveConnection.Legacy);
        ValidateLocation(path, dataRoot);
        ct.ThrowIfCancellationRequested();
        var anchor = PrepareRoot(path, expectedAnchor ?? CaptureSetupAnchor(path, dataRoot));
        using var root = new DirectoryHandle(anchor.Path, anchor.Entry);
        // Preflight every existing child before creating any provider metadata.
        foreach (var name in ProviderFolders)
            CheckChild(root, name, required: false);
        foreach (var name in ProviderFolders)
        {
            ct.ThrowIfCancellationRequested();
            anchor.Verify();
            if (root.ReadEntry(name, out _) == null)
            {
                using var created = root.CreateChildDirectory(name);
            }
            CheckChild(root, name, required: true);
        }
        root.Flush();
        var confirmed = settings.ProtectExistingInstallers().ProtectItchPackages() with
        {
            GameArchiveRoot = StoreInstallPathHelper.ToStoredPath(path, portable || !Path.IsPathRooted(selected), dataRoot),
            GameArchivePosition = Position(root), GameArchiveMountDepth = GogArchiveVolume.MountBoundaryDepth(anchor),
            GogArchiveDirectory = null, ItchArchiveDirectory = null,
            ArchiveRemovalLimited = !ProbeNoReplace(root)
        };
        ct.ThrowIfCancellationRequested();
        try
        {
            // Confirm with the existing provider-specific marker and manifest contracts.
            var gog = GogArchiveVolume.Confirm(confirmed with { GameArchiveRoot = path });
            var snapshot = new GogArchiveManifestStore().LoadAsync(gog, ct).GetAwaiter().GetResult();
            if (snapshot.Status is not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing))
                throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
            confirmed = confirmed with { GogArchiveIdentity = gog.GogArchiveIdentity };
            ct.ThrowIfCancellationRequested();
            var itch = new ItchArchiveStore(dataRoot).Configure(Path.Combine(path, DownloadSettings.ItchArchiveFolder),
                portable, confirmed, importExisting: true);
            confirmed = confirmed with { ItchArchiveIdentity = itch.Id, ItchArchiveInode = itch.Inode, ItchArchiveFileSystem = itch.FileSystem };
            ct.ThrowIfCancellationRequested();
            confirmed = confirmed with { LocalArchiveIdentity = LocalArchiveStore.ConfirmSharedArchive(dataRoot, confirmed) };
        }
        catch (IOException ex) when (confirmed.ArchiveRemovalLimited &&
            (ex.HResult is 22 or 38 or 95 || ex is LocalArchiveException { Failure: LocalArchiveFailure.UnsupportedFileSystem }))
        {
            throw new GameArchiveConfigurationException(GameArchiveConnection.Unsupported, ex);
        }
        anchor.Verify();
        Validate(confirmed, dataRoot);
        return confirmed;
    }

    private static void ValidateExistingProviders(DownloadSettings settings, string path, string dataRoot)
    {
        Validate(settings, dataRoot);
        _ = GogArchiveVolume.Validate(settings with { GameArchiveRoot = path });
        _ = new ItchArchiveStore(dataRoot).Current(settings);
        new LocalArchiveStore(dataRoot, sharedSettings: settings).ValidateConnection();
    }

    private static string Position(DirectoryHandle root)
    {
        if (root.ReadExtFileSystemBinding() is { } ext) return "E" + ext;
        // A reusable device number/inode cannot identify a non-ext medium across remounts.
        if (root.ReadUniqueMountId() is not { } mount ||
            !Guid.TryParse(File.ReadAllText("/proc/sys/kernel/random/boot_id"), out var boot))
            throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
        return FormattableString.Invariant($"M{boot:N}:{mount}:{root.Identity.DeviceMajor:X8}{root.Identity.DeviceMinor:X8}:{root.Identity.Inode:X16}");
    }

    private static void CheckChild(DirectoryHandle root, string name, bool required)
    {
        var entry = root.ReadEntry(name, out _);
        if (entry == null)
        {
            if (required) throw new GameArchiveConfigurationException(GameArchiveConnection.Missing);
            return;
        }
        if (!entry.Value.IsDirectory || entry.Value.MountId != root.Identity.MountId || entry == root.Identity)
            throw new GameArchiveConfigurationException(GameArchiveConnection.Different);
        using var child = root.OpenChildDirectory(name, entry.Value);
        // A provider's own marker must never be established over another provider's metadata.
        if (name != DownloadSettings.GogArchiveFolder && (child.ReadEntry(GogArchiveVolume.MarkerName, out _) != null ||
                child.ReadEntry(GogArchiveManifest.FileName, out _) != null) ||
            name != DownloadSettings.ItchArchiveFolder && (child.ReadEntry(ItchArchiveStore.MarkerName, out _) != null ||
                child.ReadEntry(ItchArchiveStore.ManifestName, out _) != null) ||
            name != DownloadSettings.LocalArchiveFolder && child.ReadEntry(LocalArchiveManifest.MetadataDirectory, out _) != null)
            throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
    }

    internal static bool ConflictsWithInstallation(DownloadSettings? settings, string? installation, string dataRoot)
    {
        if (settings?.GameArchiveRoot == null || string.IsNullOrWhiteSpace(installation)) return false;
        var root = Resolve(settings.GameArchiveRoot, dataRoot);
        var path = Path.GetFullPath(installation);
        return ItchArchiveStore.Overlaps(root, path) ||
            StoreDirectoryDeletionHelper.IsWithinMountedLocation(root, path) ||
            StoreDirectoryDeletionHelper.IsWithinMountedLocation(path, root);
    }

    private static string ExistingAncestor(string path)
    {
        while (ReadEntryIdentity(path) == null && Path.GetDirectoryName(path) is { } parent)
            path = parent;
        return path;
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity PrepareRoot(string path,
        StoreDirectoryDeletionHelper.DirectoryIdentity anchor)
    {
        anchor.Verify();
        if (!StoreMutationSafety.Contains(anchor.Path, path))
            throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
        if (FileSystemPathIdentity.Equals(anchor.Path, path)) return anchor;
        var current = new DirectoryHandle(anchor.Path, anchor.Entry);
        try
        {
            foreach (var name in Path.GetRelativePath(anchor.Path, path).Split(Path.DirectorySeparatorChar))
            {
                anchor.Verify();
                var entry = current.ReadEntry(name, out _);
                if (entry is { } existing && (!existing.IsDirectory || existing.MountId != anchor.Entry.MountId))
                    throw new GameArchiveConfigurationException(GameArchiveConnection.Different);
                var next = entry == null ? current.CreateChildDirectory(name) : current.OpenChildDirectory(name, entry.Value);
                try { if (entry == null) current.Flush(); }
                catch { next.Dispose(); throw; }
                current.Dispose();
                current = next;
            }
            var result = new StoreDirectoryDeletionHelper.DirectoryIdentity(path, current.Identity);
            anchor.Verify();
            result.Verify();
            return result;
        }
        finally { current.Dispose(); }
    }

    private static void ValidateLocation(string path, string dataRoot)
    {
        if (StoreInstallPathSafety.IsDangerousInstallPath(path) || StoreMutationSafety.Contains(path, dataRoot) ||
            StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path))
            throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
        var existingParent = ExistingAncestor(path);
        foreach (var name in new[] { "Library", "State", "Backups", "Home", "Cache", "Themes", "Runners", "GogOfflineInstallers", ItchDownloadPlan.RelativeRoot })
        {
            var other = Path.Combine(dataRoot, name);
            if (ItchArchiveStore.Overlaps(path, other) ||
                StoreDirectoryDeletionHelper.IsWithinMountedLocation(other, existingParent) ||
                StoreDirectoryDeletionHelper.IsWithinMountedLocation(path, other))
                throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
        }
    }

    // Use the very same capability test as the removal executor. The temporary
    // workspace is empty when it returns and no user content participates.
    private static bool ProbeNoReplace(DirectoryHandle root)
    {
        var name = ".retromind-archive-probe-" + Guid.NewGuid().ToString("N");
        try
        {
            using var workspace = ArchiveRemovalExecutor.CreateWorkspace(root, name);
            root.RemoveEmptyChildDirectory(name, workspace.Identity);
            return true;
        }
        catch (ArchiveRemovalUnsupportedFileSystem) { return false; }
    }
}
