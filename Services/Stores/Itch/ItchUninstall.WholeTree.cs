using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Retromind.Helpers;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchWholeRemoval(string StoredPath, ItchRemovalVolume Volume, ItchRemovalVolume Parent,
    ItchRemovalEntry Ownership, ItchRemovalEntry[] Entries);

internal static partial class ItchUninstall
{
    internal static StoreDirectoryDeletionHelper.DirectoryIdentity CaptureWholeGame(string dataRoot,
        ItchUpdateTarget target, string path)
    {
        VerifyWholeGamePath(dataRoot, target, path);
        var directory = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true);
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        if (!target.MatchesReceipt(ItchInstallation.ReadReceipt(directory)) ||
            new[] { "pfx", "drive_c", "dosdevices", WinePrefixService.PrefixDeletionOwnerMarker }
                .Any(name => root.ReadEntry(name, out _) != null))
            throw new ItchException(ItchFailure.TargetOccupied);
        return directory;
    }

    private static void VerifyWholeGamePath(string dataRoot, ItchUpdateTarget target, string path)
    {
        if (!StoreInstallPathHelper.TryResolveStoredPath(target.StoredPath, out var saved, dataRoot) ||
            !FileSystemPathIdentity.Equals(saved, path) || StoreInstallPathSafety.IsDangerousInstallPath(path) ||
            StoreMutationSafety.Contains(path, dataRoot) ||
            IsWithin("State") || IsWithin("Backups") || IsWithin("Library/Prefixes") ||
            StoreMutationSafety.Contains(path, Path.Combine(dataRoot, ItchDownloadPlan.RelativeRoot)))
            throw new ItchException(ItchFailure.TargetOccupied);

        bool IsWithin(string relative) => StoreMutationSafety.Contains(Path.Combine(dataRoot, relative), path);
    }

    internal static ItchWholeRemoval PreviewWholeTree(StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        string storedPath, ItchUpdateTarget target, bool entireGame, string? protectedArchiveHash = null)
    {
        var ownershipName = entireGame ? ItchPackageExtractor.ReceiptName : WinePrefixService.PrefixDeletionOwnerMarker;
        var parent = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(directory.Path)!);
        using var parentHandle = new DirectoryHandle(parent.Path, parent.Entry);
        using var root = parentHandle.OpenChildDirectory(Path.GetFileName(directory.Path), directory.Entry);
        if (!HasTreeOwner(directory, root, target, entireGame) ||
            !entireGame && !WinePrefixService.ConfirmsPrefixDeletionOwner(directory.Path, target.Installation.ItemId))
            throw new ItchException(ItchFailure.TargetOccupied);

        var ownership = CaptureRegular(root, ownershipName, ownershipName);
        if (entireGame && ItchInstallation.ReadReceipt(directory) is { PackageOrigin: ItchPackageOrigin.ManualFile } receipt)
            protectedArchiveHash = receipt.Sha256;
        var entries = new List<ItchRemovalEntry>();
        long pathLength = 0;
        Visit(root, "");
        if (entries.Count > ItchOriginalFiles.MaxEntries)
            throw new ItchException(ItchFailure.ItchTreeUnsupported);
        if (root.ObserveFile(ownershipName) != ownership.Stamp || !HasTreeOwner(directory, root, target, entireGame))
            throw new ItchException(ItchFailure.ItchTreeChanged);
        directory.Verify();
        return new(storedPath, Volume(root), Volume(parentHandle), ownership, entries.ToArray());

        void Visit(DirectoryHandle folder, string prefix)
        {
            foreach (var name in folder.EnumerateNames().Order(StringComparer.Ordinal))
            {
                if (prefix.Length == 0 && name == ownershipName)
                    continue;
                var relative = prefix.Length == 0 ? name : $"{prefix}/{name}";
                _ = WholeTreePathParts(relative);
                pathLength += relative.Length;
                if (pathLength > 32L * 1024 * 1024 || entries.Count >= ItchOriginalFiles.MaxEntries ||
                    folder.ReadEntry(name, out var links) is not { } entry || entry.MountId != root.Identity.MountId)
                    throw new ItchException(ItchFailure.ItchTreeUnsupported);
                if (entry.IsDirectory)
                {
                    using var child = folder.OpenChildDirectory(name, entry);
                    var stamp = child.ObserveDirectory();
                    if (entireGame && (child.ReadEntry(WinePrefixService.PrefixDeletionOwnerMarker, out _) != null ||
                        child.ReadEntry("drive_c", out _) != null && child.ReadEntry("dosdevices", out _) != null))
                        throw new ItchException(ItchFailure.TargetOccupied);
                    Visit(child, relative);
                    entries.Add(new(relative, stamp, null, folder.Identity.Inode));
                }
                else if (links == 1 && entry.IsLink)
                {
                    var (stamp, link) = folder.ReadLink(name);
                    entries.Add(new(relative, stamp, null, folder.Identity.Inode, link));
                }
                else if (links == 1 && entry.IsRegularFile)
                {
                    var file = CaptureRegular(folder, name, relative);
                    if (file.Sha256 != protectedArchiveHash)
                        entries.Add(file);
                }
                else
                    throw new ItchException(ItchFailure.ItchTreeUnsupported);
            }
        }
    }

    private static void VerifyPrefixBeforeGame(StoreDirectoryDeletionHelper.DirectoryIdentity journal,
        ItchUpdateTarget target, ItchWholeRemoval plan, string path)
    {
        if (Read<ItchRemovalResult>(journal, "prefix-result.json") != null)
            return;
        var parent = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
        using var rootParent = new DirectoryHandle(parent.Path, parent.Entry);
        if (!MatchesVolume(plan.Parent, Volume(rootParent)))
            throw new ItchException(ItchFailure.TargetUnavailable);
        var cleanup = Read<ItchRemovalResult>(journal, "prefix-cleanup.json");
        if (cleanup != null && !cleanup.Leftovers && rootParent.ReadEntry(Path.GetFileName(path), out _) == null)
            return;
        var directory = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true);
        using var root = rootParent.OpenChildDirectory(Path.GetFileName(path), directory.Entry);
        if (!MatchesVolume(plan.Volume, Volume(root)))
            throw new ItchException(ItchFailure.TargetUnavailable);
        if (cleanup == null)
            VerifyWholeTreeOwner(directory, root, target, plan.Ownership, entireGame: false);
    }

    private static ItchRemovalResult ExecuteWholeTree(StoreDirectoryDeletionHelper.DirectoryIdentity journal,
        ItchUpdateTarget target, ItchWholeRemoval plan, string path, Guid transaction, bool entireGame,
        Action? afterMove, Action? checkGuard)
    {
        var scope = entireGame ? "whole" : "prefix";
        var resultName = $"{scope}-result.json";
        var cleanupName = $"{scope}-cleanup.json";
        var workName = $"{scope}-quarantine.json";
        var quarantineName = $".retromind-itch-removal-{transaction:N}-{scope}";
        if (Read<ItchRemovalResult>(journal, resultName) is { } completed)
            return completed;

        var ownershipName = entireGame ? ItchPackageExtractor.ReceiptName : WinePrefixService.PrefixDeletionOwnerMarker;
        if (plan.Ownership?.Path != ownershipName || !ItchPackageTransfer.IsValidHash(plan.Ownership.Sha256) ||
            plan.Entries is not { Length: <= ItchOriginalFiles.MaxEntries } ||
            plan.Entries.Any(entry => entry == null || entry.Path == ownershipName) ||
            plan.Entries.Select(entry => entry.Path).Distinct(StringComparer.Ordinal).Count() != plan.Entries.Length)
            throw new ItchException(ItchFailure.Storage);
        var parent = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
        using var rootParent = new DirectoryHandle(parent.Path, parent.Entry);
        if (!MatchesVolume(plan.Parent, Volume(rootParent)))
            throw new ItchException(ItchFailure.TargetUnavailable);
        var cleanup = Read<ItchRemovalResult>(journal, cleanupName);
        checkGuard?.Invoke();
        if (cleanup != null && !cleanup.Leftovers && rootParent.ReadEntry(Path.GetFileName(path), out _) == null)
            return Finish(false);
        var directory = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true);
        using var root = rootParent.OpenChildDirectory(Path.GetFileName(path), directory.Entry);
        if (!MatchesVolume(plan.Volume, Volume(root)))
            throw new ItchException(ItchFailure.TargetUnavailable);

        if (cleanup == null)
        {
            VerifyWholeTreeOwner(directory, root, target, plan.Ownership, entireGame);
            bool left;
            using (var quarantine = OpenQuarantine(root, journal, quarantineName, workName))
                left = RemoveEntries(directory, root, quarantine, plan.Entries, wholeTree: true, afterMove, checkGuard);
            cleanup = new(left || HasOtherEntries());
            Write(journal, cleanupName, cleanup);
        }

        checkGuard?.Invoke();
        directory.Verify();
        var leftovers = cleanup.Leftovers || HasOtherEntries();
        if (!cleanup.Leftovers && root.ReadEntry(quarantineName, out _) != null)
        {
            using var quarantine = OpenQuarantine(root, journal, quarantineName, workName);
            if (!leftovers || quarantine.ReadEntry(ownershipName, out _) != null)
                leftovers |= !RemoveEntry(root, ownershipName, quarantine, ownershipName, plan.Ownership, afterMove: null);
        }
        RemoveQuarantine(root, journal, quarantineName, workName);
        if (!leftovers && !root.EnumerateNames().Any())
        {
            parent.Verify();
            rootParent.RemoveEmptyChildDirectory(Path.GetFileName(path), directory.Entry);
            rootParent.Flush();
        }
        return Finish(leftovers || rootParent.ReadEntry(Path.GetFileName(path), out _) != null);

        bool HasOtherEntries() => root.EnumerateNames().Any(name => name != ownershipName && name != quarantineName);

        ItchRemovalResult Finish(bool left)
        {
            var result = new ItchRemovalResult(left);
            Write(journal, resultName, result);
            return result;
        }
    }

    private static void VerifyWholeTreeOwner(StoreDirectoryDeletionHelper.DirectoryIdentity directory, DirectoryHandle root,
        ItchUpdateTarget target, ItchRemovalEntry ownership, bool entireGame)
    {
        var name = entireGame ? ItchPackageExtractor.ReceiptName : WinePrefixService.PrefixDeletionOwnerMarker;
        var expected = ownership.Stamp with { Identity = ownership.Stamp.Identity with { MountId = root.Identity.MountId } };
        if (ownership.Path != name || !HasTreeOwner(directory, root, target, entireGame) ||
            root.ObserveFile(name) is not { } marker || marker != expected ||
            !MatchesFile(root, name, marker, ownership.Sha256!))
            throw new ItchException(ItchFailure.TargetUnavailable);
    }

    private static bool HasTreeOwner(StoreDirectoryDeletionHelper.DirectoryIdentity directory, DirectoryHandle root,
        ItchUpdateTarget target, bool entireGame)
    {
        if (entireGame)
            return target.MatchesReceipt(ItchInstallation.ReadReceipt(directory));
        const string marker = WinePrefixService.PrefixDeletionOwnerMarker;
        if (root.ReadRegularFile(marker) is not { } entry)
            return false;
        using var file = root.OpenRegularFile(marker, FileMode.Open, FileAccess.Read, entry, out _);
        if (file.Length is <= 0 or > 1024)
            return false;
        using var reader = new StreamReader(file);
        return reader.ReadToEnd() == target.Installation.ItemId;
    }

    private static ItchRemovalEntry CaptureRegular(DirectoryHandle folder, string name, string relative)
    {
        var stamp = folder.ObserveFile(name) ?? throw new ItchException(ItchFailure.ItchTreeChanged);
        using var file = folder.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
        var hash = Convert.ToHexString(SHA256.HashData(file));
        if (folder.ObserveOpenedFile(file) != stamp || folder.ObserveFile(name) != stamp)
            throw new ItchException(ItchFailure.ItchTreeChanged);
        return new(relative, stamp, hash, folder.Identity.Inode);
    }

    private static string[] WholeTreePathParts(string path)
    {
        var parts = path.Split('/');
        if (path.Length > 4096 || parts.Length > 64 ||
            parts.Any(part => part.Length is 0 or > 255 || part is "." or ".." || part.Contains('\0')))
            throw new ItchException(ItchFailure.ItchTreeUnsupported);
        return parts;
    }
}
