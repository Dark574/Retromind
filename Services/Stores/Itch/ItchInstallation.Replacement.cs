using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchInstallation
{
    private const string ExchangeName = "exchange.json";
    private const string RetiredName = "retired.json";
    private const long MaxRetiredBytes = 160L * 1024 * 1024;
    private sealed record ExchangeRecord(string Candidate, ulong NewInode, string RetiredSha256, UnixFileMode PreviousMode);

    internal (StoreDirectoryDeletionHelper.DirectoryIdentity Directory, ItchInstallReceipt Receipt) OpenPrevious(
        StoreDirectoryDeletionHelper.DirectoryIdentity root)
    {
        root.Verify();
        var previous = Plan.Replacement ?? throw new InvalidOperationException("Expected a replacement order.");
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(root.Path, FinalName));
        var record = ReadReceipt(directory);
        if (directory.Entry.MountId != root.Entry.MountId || !IsPrevious(record, previous, directory))
            throw new ItchException(ItchFailure.TargetOccupied);
        return (directory, record!);
    }

    internal ItchInstallReceipt PublishReplacement(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work, ItchExtractedTree extracted, ItchReplacementTree tree,
        ItchLocalPackage package, ItchLaunchTarget launch, ItchPackageFile source)
    {
        if (ReadExchange(work) != null)
            throw new ItchException(ItchFailure.ItchCommitPending);
        var (old, _) = OpenPrevious(root);
        var candidate = extracted.Directory;
        var receipt = WriteReceipt(extracted, package, launch);
        using (var directory = new LinuxFileSystemHelper.DirectoryHandle(candidate.Path, candidate.Entry))
        {
            directory.SetMode(tree.PreviousRootMode);
            directory.Flush();
        }
        var inventory = Path.Combine(work.Path, RetiredName);
        ItchPackageTransfer.WriteRecord(work, inventory, tree.PreviousEntries);
        var inventoryHash = ReadRetiredHash(work);
        var record = new ExchangeRecord(Path.GetFileName(candidate.Path), candidate.Entry.Inode, inventoryHash, tree.PreviousRootMode);
        ItchPackageTransfer.WriteRecord(work, Path.Combine(work.Path, ExchangeName), record);
        root.Verify();
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        parent.Flush();
        var current = ItchReplacementTree.ReadState(old, CancellationToken.None);
        if (current.Hash != tree.PreviousTreeHash || current.Mode != tree.PreviousRootMode)
            throw new ItchException(ItchFailure.ItchTreeChanged);
        if (IsInUse(old.Path))
            throw new ItchException(ItchFailure.ItchGameActive);
        source.Verify();
        candidate.Verify();
        parent.ExchangeDirectories(record.Candidate, candidate.Entry, FinalName, old.Entry);
        try
        {
            parent.Flush();
            root.Verify();
            if (parent.ReadEntry(FinalName, out _) != candidate.Entry || parent.ReadEntry(record.Candidate, out _) != old.Entry)
                throw new ItchException(ItchFailure.ItchCommitPending);
        }
        catch (IOException)
        {
            throw new ItchException(ItchFailure.ItchCommitPending);
        }
        return receipt;
    }

    internal static bool IsInUse(string directory)
    {
        foreach (var proc in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(proc), out var pid) || pid == Environment.ProcessId)
                continue;
            if (PointsInside(Path.Combine(proc, "exe")) || PointsInside(Path.Combine(proc, "cwd")))
                return true;
        }
        return false;

        bool PointsInside(string link)
        {
            try
            {
                var target = new FileInfo(link).LinkTarget;
                if (target?.EndsWith(" (deleted)", StringComparison.Ordinal) == true)
                    target = target[..^10];
                return target != null && Path.IsPathFullyQualified(target) && StoreMutationSafety.Contains(directory, target);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private ExchangeRecord? ReadExchange(StoreDirectoryDeletionHelper.DirectoryIdentity work)
    {
        var record = ItchPackageTransfer.ReadRecord<ExchangeRecord>(work, Path.Combine(work.Path, ExchangeName));
        if (record == null)
            return null;
        var prefix = $".extract-{job.Id:N}-";
        if (Plan.Replacement == null || record.Candidate == null || !record.Candidate.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(record.Candidate.AsSpan(prefix.Length), "N", out _) || record.NewInode == 0 ||
            !ItchPackageTransfer.IsValidHash(record.RetiredSha256) || (record.PreviousMode & ~(UnixFileMode)0x1ff) != 0)
            throw new ItchException(ItchFailure.Storage);
        return record;
    }

    private bool KeepOrReleaseExchangedTree(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work, bool committedCleanup)
    {
        var exchange = ReadExchange(work);
        if (exchange == null)
            return false;
        root.Verify();
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        var installed = parent.ReadEntry(FinalName, out _);
        var staged = parent.ReadEntry(exchange.Candidate, out _);
        var previous = Plan.Replacement!;
        if (installed is { IsDirectory: true } before && before.Inode == previous.Inode && before.MountId == root.Entry.MountId &&
            (staged == null || staged is { IsDirectory: true } extracted && extracted.Inode == exchange.NewInode &&
                extracted.MountId == before.MountId))
        {
            _ = OpenPrevious(root);
            // No exchange took place. Keep the candidate marker until the existing cleanup removes the candidate.
            DeleteWorkFiles(work, [ExchangeName, RetiredName]);
            return false;
        }
        if (installed is not { IsDirectory: true } live || live.Inode != exchange.NewInode || live.MountId != root.Entry.MountId ||
            staged != null && (staged is not { IsDirectory: true } parked || parked.Inode != previous.Inode || parked.MountId != live.MountId))
            throw new ItchException(ItchFailure.ItchCommitPending);
        if (!committedCleanup)
            return true;
        if (job.State != DownloadState.Completed || Recover(root) == null)
            throw new ItchException(ItchFailure.ItchCommitPending);

        parent.Flush();
        if (staged is { } old)
        {
            using var retired = parent.OpenChildDirectory(exchange.Candidate, old);
            var inventory = ReadRetired(work, exchange);
            if (retired.ObserveDirectory().Mode != exchange.PreviousMode)
                throw new ItchException(ItchFailure.ItchTreeChanged);
            // Check the whole remaining tree before removing anything. Missing entries are allowed
            // so that deletion can continue after an interruption in this cleanup phase.
            WalkRetired(retired, "", inventory, delete: false);
            WalkRetired(retired, "", inventory, delete: true);
            parent.RemoveEmptyChildDirectory(exchange.Candidate, old);
            parent.Flush();
            if (parent.ReadEntry(exchange.Candidate, out _) != null)
                throw new ItchException(ItchFailure.ItchTreeChanged);
        }
        DeleteWorkFiles(work, ["candidate.json", RetiredName, ExchangeName]);
        return true;
    }

    private static FileStream OpenRetired(StoreDirectoryDeletionHelper.DirectoryIdentity work)
    {
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(work.Path, work.Entry);
        return OpenRetired(directory);
    }

    private static FileStream OpenRetired(LinuxFileSystemHelper.DirectoryHandle directory)
    {
        var entry = directory.ReadRegularFile(RetiredName) ?? throw new ItchException(ItchFailure.Storage);
        var stream = directory.OpenRegularFile(RetiredName, FileMode.Open, FileAccess.Read, entry, out _);
        if (stream.Length is > 0 and <= MaxRetiredBytes)
            return stream;
        stream.Dispose();
        throw new ItchException(ItchFailure.Storage);
    }

    private static string ReadRetiredHash(StoreDirectoryDeletionHelper.DirectoryIdentity work)
    {
        using var stream = OpenRetired(work);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static Dictionary<string, LinuxFileSystemHelper.FileStamp> ReadRetired(
        StoreDirectoryDeletionHelper.DirectoryIdentity work, ExchangeRecord exchange)
    {
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(work.Path, work.Entry);
        var observed = directory.ObserveFile(RetiredName) ?? throw new ItchException(ItchFailure.Storage);
        using var stream = OpenRetired(directory);
        if (Convert.ToHexString(SHA256.HashData(stream)) != exchange.RetiredSha256)
            throw new ItchException(ItchFailure.Storage);
        stream.Position = 0;
        ItchRetiredEntry[]? entries;
        try { entries = System.Text.Json.JsonSerializer.Deserialize<ItchRetiredEntry[]>(stream); }
        catch (System.Text.Json.JsonException) { throw new ItchException(ItchFailure.Storage); }
        if (entries == null || entries.Length > ItchOriginalFiles.MaxEntries ||
            directory.ObserveOpenedFile(stream) != observed || directory.ObserveFile(RetiredName) != observed)
            throw new ItchException(ItchFailure.Storage);
        var inventory = new Dictionary<string, LinuxFileSystemHelper.FileStamp>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (entry?.Path == null || !inventory.TryAdd(entry.Path, entry.Stamp))
                throw new ItchException(ItchFailure.Storage);
        return inventory;
    }

    private static void WalkRetired(LinuxFileSystemHelper.DirectoryHandle parent, string prefix,
        IReadOnlyDictionary<string, LinuxFileSystemHelper.FileStamp> expected, bool delete)
    {
        foreach (var name in parent.EnumerateNames().ToArray())
        {
            var path = prefix.Length == 0 ? name : $"{prefix}/{name}";
            if (!expected.TryGetValue(path, out var saved))
                throw new ItchException(ItchFailure.ItchTreeChanged);
            var identity = saved.Identity with { MountId = parent.Identity.MountId };
            if (parent.ReadEntry(name, out _) != identity)
                throw new ItchException(ItchFailure.ItchTreeChanged);
            if (identity.IsDirectory)
            {
                using var child = parent.OpenChildDirectory(name, identity);
                if (child.ObserveDirectory().Mode != saved.Mode)
                    throw new ItchException(ItchFailure.ItchTreeChanged);
                WalkRetired(child, path, expected, delete);
                if (delete)
                    parent.RemoveEmptyChildDirectory(name, identity);
            }
            else if (identity.IsLink)
            {
                var stamp = saved with { Identity = identity };
                if (parent.ReadLink(name).Stamp != stamp || delete && !parent.RemoveVerifiedLink(name, stamp))
                    throw new ItchException(ItchFailure.ItchTreeChanged);
            }
            else
            {
                var stamp = saved with { Identity = identity };
                if (parent.ObserveFile(name) != stamp || delete &&
                    parent.RemoveVerifiedFile(name, stamp) != LinuxFileSystemHelper.VerifiedFileRemoval.Removed)
                    throw new ItchException(ItchFailure.ItchTreeChanged);
            }
        }
        if (delete)
            parent.Flush();
    }
}
