using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Retromind.Helpers;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchRemovalEntry(string Path, FileStamp Stamp, string? Sha256, ulong ParentInode, string? LinkTarget = null);
internal sealed record ItchRemovalVolume(EntryIdentity Directory, string Boot, ulong? Mount, string? FileSystem);
internal sealed record ItchRemovalPlan(ItchUpdateTarget Target, string? FilesHash, ItchRemovalVolume? Volume,
    Guid Transaction, ItchRemovalEntry[] Remove, string[] Keep, ItchRemovalEntry[] Metadata,
    ItchWholeRemoval? WholeGame = null, ItchWholeRemoval? Prefix = null);
internal sealed record ItchRemovalResult(bool Leftovers, bool PrefixLeftovers = false);

internal static partial class ItchUninstall
{
    private const string PlanName = "plan.json";
    private sealed record Cleanup(bool Leftovers, ItchRemovalEntry[] Metadata, ItchRemovalVolume Parent);
    private const string CleanupName = "cleanup.json";
    private const string ResultName = "result.json";
    private const string BootId = "/proc/sys/kernel/random/boot_id";
    private const long MaxPlanBytes = 160L * 1024 * 1024;

    private static string JournalPath(string dataRoot, ItchUpdateTarget target) =>
        Path.Combine(dataRoot, "State", "Downloads", "Itch", $"uninstall-{target.Installation.Receipt!.Token}");

    internal static bool IsPending(string dataRoot, ItchUpdateTarget target) =>
        ReadEntryIdentity(JournalPath(dataRoot, target)) != null;

    internal static ItchRemovalPlan? ReadPlan(string dataRoot, ItchUpdateTarget target)
    {
        if (!IsPending(dataRoot, target))
            return null;
        var journal = StoreDirectoryDeletionHelper.CaptureDirectory(JournalPath(dataRoot, target));
        var plan = Read<ItchRemovalPlan>(journal, PlanName, MaxPlanBytes);
        // No installation files are touched until the plan itself is durable.
        if (plan == null)
            return null;
        if (plan.Target != target || plan.Transaction == Guid.Empty ||
            (plan.FilesHash != null
                ? !ItchPackageTransfer.IsValidHash(plan.FilesHash) || plan.Volume is not { Directory.IsDirectory: true } || plan.WholeGame != null
                : plan.WholeGame == null && plan.Prefix == null) ||
            plan.Remove is not { Length: <= ItchOriginalFiles.MaxEntries } || plan.Keep is not { Length: <= ItchOriginalFiles.MaxEntries } ||
            plan.WholeGame is { } whole && whole.StoredPath != target.StoredPath)
            throw new ItchException(ItchFailure.Storage);
        return plan;
    }

    internal static ItchRemovalPlan? Preview(string dataRoot, ItchUpdateTarget target, string path,
        IReadOnlyList<string> protectedPaths)
    {
        var receipt = target.ReadReceipt(dataRoot);
        if (receipt?.Version != ItchOriginalFiles.Version)
            return null;
        var directory = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true);
        var originals = ItchOriginalFiles.Read(directory, receipt);
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        var remove = new List<ItchRemovalEntry>();
        var keep = new List<string>();
        Visit(root, "");
        directory.Verify();
        var metadata = new[] { ItchPackageExtractor.ReceiptName, ItchOriginalFiles.Name }.Select(name =>
        {
            var stamp = root.ObserveFile(name) ?? throw new ItchException(ItchFailure.ItchTreeChanged);
            using var file = root.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
            var hash = Convert.ToHexString(SHA256.HashData(file));
            if (root.ObserveOpenedFile(file) != stamp || root.ObserveFile(name) != stamp ||
                name == ItchOriginalFiles.Name && hash != receipt.FilesSha256)
                throw new ItchException(ItchFailure.ItchTreeChanged);
            return new ItchRemovalEntry(name, stamp, hash, root.Identity.Inode);
        }).ToArray();
        if (target.ReadReceipt(dataRoot)?.FilesSha256 != receipt.FilesSha256)
            throw new ItchException(ItchFailure.ItchTreeChanged);
        return new(target, receipt.FilesSha256!, Volume(root), Guid.NewGuid(), remove.ToArray(), keep.ToArray(), metadata);

        bool Visit(DirectoryHandle parent, string prefix)
        {
            var emptyAfterRemoval = true;
            foreach (var name in parent.EnumerateNames().Order(StringComparer.Ordinal))
            {
                if (prefix.Length == 0 && name is ItchPackageExtractor.ReceiptName or ItchOriginalFiles.Name)
                    continue;
                if (keep.Count == ItchOriginalFiles.MaxEntries)
                    throw new ItchException(ItchFailure.ItchTreeUnsupported);
                var relative = prefix.Length == 0 ? name : $"{prefix}/{name}";
                var absolute = Path.Combine(directory.Path, relative);
                if (originals.TryGetValue(relative, out var original) &&
                    !protectedPaths.Any(protectedPath => StoreMutationSafety.Contains(protectedPath, absolute)) &&
                    parent.ReadEntry(name, out var links) is { } entry && entry.MountId == parent.Identity.MountId)
                {
                    if (entry.IsDirectory && original.Directory)
                    {
                        using var child = parent.OpenChildDirectory(name, entry);
                        var childStamp = child.ObserveDirectory();
                        var childrenRemoved = Visit(child, relative);
                        if (childrenRemoved && childStamp.Mode == original.Mode)
                        {
                            remove.Add(new(relative, childStamp, null, parent.Identity.Inode));
                            continue;
                        }
                    }
                    else if (entry.IsRegularFile && links == 1 && !original.Directory &&
                             !(receipt.PackageOrigin == ItchPackageOrigin.ManualFile && original.Sha256 == receipt.Sha256) &&
                             parent.ObserveFile(name) is { } stamp && stamp.Size == original.Size &&
                             stamp.Mode == original.Mode &&
                             MatchesFile(parent, name, stamp, original.Sha256!))
                    {
                        remove.Add(new(relative, stamp, original.Sha256, parent.Identity.Inode));
                        continue;
                    }
                }
                emptyAfterRemoval = false;
                keep.Add(relative);
            }
            return emptyAfterRemoval;
        }
    }

    internal static void Confirm(string dataRoot, ItchRemovalPlan plan)
    {
        var journal = StoreDirectoryDeletionHelper.PrepareDirectory(JournalPath(dataRoot, plan.Target));
        if (ReadPlan(dataRoot, plan.Target) != null)
            throw new ItchException(ItchFailure.Storage);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(journal, Path.Combine(journal.Path, PlanName), stream =>
        {
            JsonSerializer.Serialize(stream, plan);
            if (stream.Length > MaxPlanBytes)
                throw new ItchException(ItchFailure.ItchTreeUnsupported);
            ((FileStream)stream).Flush(flushToDisk: true);
        }, singleLink: true);
        FlushDirectory(journal.Path);
        // Persist newly created State directory entries before making the first change on the game volume.
        for (var path = Path.GetDirectoryName(journal.Path)!; ; path = Path.GetDirectoryName(path)!)
        {
            FlushDirectory(path);
            if (FileSystemPathIdentity.Equals(path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot))))
                break;
        }
    }

    internal static ItchRemovalResult Execute(string dataRoot, string path, ItchRemovalPlan plan,
        Action? afterMove = null, Action? checkGuard = null)
    {
        var journal = StoreDirectoryDeletionHelper.CaptureDirectory(JournalPath(dataRoot, plan.Target));
        if (ReadPlan(dataRoot, plan.Target) is not { } saved || saved.Transaction != plan.Transaction ||
            !StoreInstallPathHelper.TryResolveStoredPath(saved.Target.StoredPath, out var expectedPath, dataRoot) ||
            !FileSystemPathIdentity.Equals(path, expectedPath))
            throw new ItchException(ItchFailure.Storage);
        plan = saved;
        string? prefixPath = null;
        if (plan.Prefix is { } expectedPrefix &&
            (!StoreInstallPathHelper.TryResolveStoredPath(expectedPrefix.StoredPath, out prefixPath, dataRoot) ||
             StoreMutationSafety.Contains(path, prefixPath) || StoreMutationSafety.Contains(prefixPath, path) ||
             !WinePrefixService.IsManagedPrefixDeletionLocation(prefixPath, Path.Combine(dataRoot, "Library"))))
            throw new ItchException(ItchFailure.TargetUnavailable);

        if (plan.WholeGame != null)
            VerifyWholeGamePath(dataRoot, plan.Target, path);
        if (plan.Prefix != null)
            VerifyPrefixBeforeGame(journal, plan.Target, plan.Prefix, prefixPath!);
        var result = plan.WholeGame != null
            ? ExecuteWholeTree(journal, plan.Target, plan.WholeGame, path, plan.Transaction, entireGame: true, afterMove, checkGuard)
            : plan.FilesHash != null
                ? ExecuteOriginals(dataRoot, path, plan, journal, afterMove, checkGuard)
                : new ItchRemovalResult(true);
        return plan.Prefix != null
            ? result with { PrefixLeftovers = ExecuteWholeTree(journal, plan.Target, plan.Prefix, prefixPath!, plan.Transaction,
                entireGame: false, afterMove, checkGuard).Leftovers }
            : result;
    }

    private static ItchRemovalResult ExecuteOriginals(string dataRoot, string path, ItchRemovalPlan plan,
        StoreDirectoryDeletionHelper.DirectoryIdentity journal, Action? afterMove, Action? checkGuard)
    {
        if (Read<ItchRemovalResult>(journal, ResultName) is { } completed)
            return completed;

        var quarantineName = $".retromind-itch-removal-{plan.Transaction:N}";
        var cleanup = Read<Cleanup>(journal, CleanupName);
        var parent = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
        using var rootParent = new DirectoryHandle(parent.Path, parent.Entry);
        var parentVolume = Volume(rootParent);
        if (cleanup != null && !MatchesVolume(cleanup.Parent, parentVolume))
            throw new ItchException(ItchFailure.TargetUnavailable);
        checkGuard?.Invoke();
        if (cleanup != null && !cleanup.Leftovers && ReadEntryIdentity(path) == null)
        {
            // The empty managed directory was already removed. No further filesystem changes are needed.
            return Complete(journal, false);
        }

        var directory = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true);
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        if (plan.Volume == null || !MatchesVolume(plan.Volume, Volume(root)))
            throw new ItchException(ItchFailure.TargetUnavailable);

        if (cleanup == null)
        {
            if (plan.Target.ReadReceipt(dataRoot) is not { } receipt || receipt.FilesSha256 != plan.FilesHash ||
                receipt.Version != ItchOriginalFiles.Version)
                throw new ItchException(ItchFailure.TargetUnavailable);
            var originals = ItchOriginalFiles.Read(directory, receipt);
            ValidateEntries(plan.Remove, originals);
            bool left;
            using (var quarantine = OpenQuarantine(root, journal, quarantineName))
                left = RemoveEntries(directory, root, quarantine, plan.Remove, wholeTree: false, afterMove, checkGuard);
            directory.Verify();
            left |= HasUserEntries(root, quarantineName);
            // Retain the receipt as an ownership anchor only when the game folder still contains user files.
            cleanup = new(left, left ? [] : plan.Metadata, parentVolume);
            Write(journal, CleanupName, cleanup);
        }

        var leftovers = cleanup.Leftovers || HasUserEntries(root, quarantineName);
        if (!cleanup.Leftovers && root.ReadEntry(quarantineName, out _) != null)
        {
            using var quarantine = OpenQuarantine(root, journal, quarantineName);
            var metadata = cleanup.Metadata;
            if (metadata is not { Length: 2 } || metadata[0]?.Path != ItchPackageExtractor.ReceiptName ||
                metadata[1]?.Path != ItchOriginalFiles.Name || metadata[1].Sha256 != plan.FilesHash ||
                metadata.Any(entry => !ItchPackageTransfer.IsValidHash(entry.Sha256) || entry.ParentInode != root.Identity.Inode))
                throw new ItchException(ItchFailure.Storage);
            // Finish any file already moved before an interruption, even if a new user file now occupies the folder.
            foreach (var entry in metadata)
            {
                checkGuard?.Invoke();
                directory.Verify();
                if (!leftovers || quarantine.ReadEntry(entry.Path, out _) != null)
                    leftovers |= !RemoveEntry(root, entry.Path, quarantine, entry.Path, entry, afterMove: null);
            }
            if (quarantine.EnumerateNames().Any())
                throw new ItchException(ItchFailure.ItchTreeChanged);
        }
        checkGuard?.Invoke();
        directory.Verify();
        RemoveQuarantine(root, journal, quarantineName);
        if (!leftovers && !root.EnumerateNames().Any())
        {
            parent.Verify();
            rootParent.RemoveEmptyChildDirectory(Path.GetFileName(path), directory.Entry);
            rootParent.Flush();
            if (rootParent.ReadEntry(Path.GetFileName(path), out _) != null)
                leftovers = true;
        }
        else
            leftovers |= root.EnumerateNames().Any(name => name is not (ItchPackageExtractor.ReceiptName or ItchOriginalFiles.Name));
        return Complete(journal, leftovers);
    }

    private static bool RemoveEntries(StoreDirectoryDeletionHelper.DirectoryIdentity directory, DirectoryHandle root,
        DirectoryHandle quarantine, ItchRemovalEntry[] entries, bool wholeTree, Action? afterMove, Action? checkGuard)
    {
        var left = false;
        for (var index = 0; index < entries.Length; index++)
        {
            checkGuard?.Invoke();
            directory.Verify();
            var entry = entries[index];
            var parts = wholeTree ? WholeTreePathParts(entry.Path) : ItchPackageExtractor.PathParts(entry.Path);
            using var entryParent = OpenParent(root, parts);
            var slot = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (entryParent == null || entryParent.Identity.Inode != entry.ParentInode)
            {
                if (quarantine.ReadEntry(slot, out _) != null)
                    throw new ItchException(ItchFailure.ItchTreeChanged);
                continue;
            }
            left |= !RemoveEntry(entryParent, parts[^1], quarantine, slot, entry, afterMove);
        }
        if (quarantine.EnumerateNames().Any())
            throw new ItchException(ItchFailure.ItchTreeChanged);
        return left;
    }

    private static bool HasUserEntries(DirectoryHandle root, string quarantineName) =>
        root.EnumerateNames().Any(name =>
            name != quarantineName && name is not (ItchPackageExtractor.ReceiptName or ItchOriginalFiles.Name));

    private static bool RemoveEntry(DirectoryHandle parent, string name, DirectoryHandle quarantine, string slot,
        ItchRemovalEntry entry, Action? afterMove)
    {
        var expected = entry.Stamp with { Identity = entry.Stamp.Identity with { MountId = parent.Identity.MountId } };
        if (quarantine.ReadEntry(slot, out _) == null)
        {
            var current = parent.ReadEntry(name, out var links);
            if (current == null)
                return true;
            if (current != expected.Identity)
                return false;
            if (current.Value.IsDirectory ? !EmptyDirectory(parent, name, expected) : links != 1 ||
                (current.Value.IsLink ? parent.ReadLink(name).Stamp != expected : parent.ObserveFile(name) != expected))
                return false;
            parent.MoveEntryTo(name, quarantine, slot);
            quarantine.Flush();
            parent.Flush();
            afterMove?.Invoke();
        }

        // The atomic move may have caught a replacement at this path. Verify the isolated object before unlinking it.
        var held = quarantine.ReadEntry(slot, out var heldLinks);
        if (held == expected.Identity)
        {
            if (expected.Identity.IsDirectory && EmptyDirectory(quarantine, slot, expected))
            {
                quarantine.RemoveEmptyChildDirectory(slot, expected.Identity);
                quarantine.Flush();
                return parent.ReadEntry(name, out _) == null;
            }
            if (entry.Sha256 != null && heldLinks == 1 && quarantine.ObserveFile(slot) is { } observed &&
                RenamePreservedStamp(observed, expected) &&
                MatchesFile(quarantine, slot, observed, entry.Sha256))
            {
                if (quarantine.RemoveVerifiedFile(slot, observed) != VerifiedFileRemoval.Removed)
                    throw new ItchException(ItchFailure.ItchTreeChanged);
                quarantine.Flush();
                return parent.ReadEntry(name, out _) == null;
            }
            if (entry.LinkTarget != null && heldLinks == 1)
            {
                var link = quarantine.ReadLink(slot);
                if (RenamePreservedStamp(link.Stamp, expected) && link.Target == entry.LinkTarget)
                {
                    if (!quarantine.RemoveVerifiedLink(slot, link.Stamp))
                        throw new ItchException(ItchFailure.ItchTreeChanged);
                    quarantine.Flush();
                    return parent.ReadEntry(name, out _) == null;
                }
            }
        }

        // Never overwrite a new file which appeared at the original name while the old name was held.
        quarantine.MoveEntryTo(slot, parent, name);
        parent.Flush();
        quarantine.Flush();
        return false;
    }

    private static bool RenamePreservedStamp(FileStamp observed, FileStamp expected) =>
        (observed with { ChangeSeconds = expected.ChangeSeconds, ChangeNanoseconds = expected.ChangeNanoseconds }) == expected;

    private static ItchRemovalResult Complete(StoreDirectoryDeletionHelper.DirectoryIdentity journal, bool leftovers)
    {
        var result = new ItchRemovalResult(leftovers);
        Write(journal, ResultName, result);
        return result;
    }

    private static void RemoveQuarantine(DirectoryHandle root, StoreDirectoryDeletionHelper.DirectoryIdentity journal, string quarantineName,
        string record = "quarantine.json")
    {
        if (root.ReadEntry(quarantineName, out _) is { } scratch)
        {
            using var empty = root.OpenChildDirectory(quarantineName, scratch);
            if (Read<ItchRemovalVolume>(journal, record) is not { } saved || !MatchesVolume(saved, Volume(empty)))
                throw new ItchException(ItchFailure.ItchTreeChanged);
            root.RemoveEmptyChildDirectory(quarantineName, scratch);
        }
        root.Flush();
    }

    internal static void Release(string dataRoot, ItchUpdateTarget target)
    {
        if (!IsPending(dataRoot, target))
            return;
        var journal = StoreDirectoryDeletionHelper.CaptureDirectory(JournalPath(dataRoot, target));
        using var root = new DirectoryHandle(journal.Path, journal.Entry);
        foreach (var name in new[] { ResultName, CleanupName, "quarantine.json", "whole-result.json", "whole-cleanup.json", "whole-quarantine.json",
                     "prefix-result.json", "prefix-cleanup.json", "prefix-quarantine.json", PlanName })
        {
            if (root.ObserveFile(name) is { } stamp && root.RemoveVerifiedFile(name, stamp) != VerifiedFileRemoval.Removed)
                throw new ItchException(ItchFailure.Storage);
        }
        root.Flush();
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(journal.Path)!);
        using var parent = new DirectoryHandle(directory.Path, directory.Entry);
        parent.RemoveEmptyChildDirectory(Path.GetFileName(journal.Path), journal.Entry);
        parent.Flush();
    }

    private static DirectoryHandle OpenQuarantine(DirectoryHandle root, StoreDirectoryDeletionHelper.DirectoryIdentity journal,
        string name, string record = "quarantine.json")
    {
        var saved = Read<ItchRemovalVolume>(journal, record);
        var scratch = root.ReadEntry(name, out _) is { } entry
            ? root.OpenChildDirectory(name, entry) : root.CreateChildDirectory(name);
        try
        {
            if (scratch.ObserveDirectory().Mode != ItchOriginalFiles.DirectoryMode ||
                (saved == null ? scratch.EnumerateNames().Any() : !MatchesVolume(saved, Volume(scratch))))
                throw new ItchException(ItchFailure.ItchTreeChanged);
            if (saved == null)
            {
                root.Flush();
                Write(journal, record, Volume(scratch));
            }
            return scratch;
        }
        catch
        {
            scratch.Dispose();
            throw;
        }
    }

    private static void ValidateEntries(ItchRemovalEntry[] entries, Dictionary<string, ItchOriginalEntry> originals)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry?.Path == null || !names.Add(entry.Path) || !originals.TryGetValue(entry.Path, out var original) ||
                entry.ParentInode == 0 || original.Sha256 != entry.Sha256 || (original.Directory
                    ? !entry.Stamp.Identity.IsDirectory || entry.Stamp.Mode != original.Mode
                    : !entry.Stamp.Identity.IsRegularFile || entry.Stamp.Size != original.Size ||
                      entry.Stamp.Mode != original.Mode))
                throw new ItchException(ItchFailure.Storage);
        }
    }

    private static DirectoryHandle? OpenParent(DirectoryHandle root, string[] parts)
    {
        DirectoryHandle? parent = root.Duplicate();
        try
        {
            for (var index = 0; index < parts.Length - 1; index++)
            {
                if (parent.ReadEntry(parts[index], out _) is not { IsDirectory: true } entry ||
                    entry.MountId != root.Identity.MountId)
                    return null;
                var next = parent.OpenChildDirectory(parts[index], entry);
                parent.Dispose();
                parent = next;
            }
            var result = parent;
            parent = null;
            return result;
        }
        finally { parent?.Dispose(); }
    }

    private static bool EmptyDirectory(DirectoryHandle parent, string name, FileStamp expected)
    {
        using var child = parent.OpenChildDirectory(name, expected.Identity);
        return child.ObserveDirectory().Mode == expected.Mode && !child.EnumerateNames().Any();
    }

    private static bool MatchesFile(DirectoryHandle directory, string name, FileStamp stamp, string hash)
    {
        using var file = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
        return directory.ObserveOpenedFile(file) == stamp && Convert.ToHexString(SHA256.HashData(file)) == hash &&
               directory.ObserveOpenedFile(file) == stamp && directory.ObserveFile(name) == stamp;
    }

    private static ItchRemovalVolume Volume(DirectoryHandle directory) =>
        new(directory.Identity, File.ReadAllText(BootId).Trim(), directory.ReadUniqueMountId(), directory.ReadExtFileSystemBinding());

    private static bool MatchesVolume(ItchRemovalVolume saved, ItchRemovalVolume actual) =>
        (saved.Directory with { MountId = actual.Directory.MountId }) == actual.Directory &&
        (saved.Boot == actual.Boot
            ? saved.Directory.MountId == actual.Directory.MountId && saved.Mount == actual.Mount
            : saved.FileSystem != null && saved.FileSystem == actual.FileSystem);

    private static T? Read<T>(StoreDirectoryDeletionHelper.DirectoryIdentity root, string name, long maxBytes = 16384) where T : class =>
        ItchPackageTransfer.ReadRecord<T>(root, Path.Combine(root.Path, name), maxBytes);

    private static void Write<T>(StoreDirectoryDeletionHelper.DirectoryIdentity root, string name, T record) =>
        ItchPackageTransfer.WriteRecord(root, Path.Combine(root.Path, name), record);
}
