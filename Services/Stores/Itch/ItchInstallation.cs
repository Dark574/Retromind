using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchInstallReceipt(Guid Job, string Item, string Game, long Upload, long? Build, string Platform,
    string Sha256, ItchLaunchTarget Launch);

internal sealed partial class ItchInstallation(string dataRoot, DownloadJob job)
{
    internal string FinalName => Path.GetFileName(StoredPath);
    internal string StoredPath => Plan.GetInstallPath(GameId.ToString(CultureInfo.InvariantCulture));
    internal long GameId { get; } = long.Parse(job.StoreGameId!, CultureInfo.InvariantCulture);
    internal ItchDownloadPlan Plan => job.Itch!;
    private sealed record Candidate(string Name, ulong Inode);

    internal StoreDirectoryDeletionHelper.DirectoryIdentity Target()
    {
        try { return Plan.OpenTarget(dataRoot); }
        catch (IOException) { throw new ItchException(ItchFailure.TargetUnavailable); }
    }

    internal ItchInstallReceipt? Recover(StoreDirectoryDeletionHelper.DirectoryIdentity root)
    {
        root.Verify();
        var path = Path.Combine(root.Path, FinalName);
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) is not { } entry)
            return null;
        if (!entry.IsDirectory || entry.MountId != root.Entry.MountId)
            throw new ItchException(ItchFailure.TargetOccupied);
        StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, path);
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        var record = ItchPackageTransfer.ReadRecord<ItchInstallReceipt>(directory, Path.Combine(path, ItchPackageExtractor.ReceiptName));
        if (record == null || record.Job != job.Id || record.Item != job.ItemId || record.Game != job.StoreGameId ||
            record.Upload != Plan.UploadId || record.Build != Plan.BuildId || record.Platform != job.Platform ||
            !ItchPackageTransfer.IsValidHash(record.Sha256) || record.Launch == null ||
            !ItchLaunchTarget.IsSafe(record.Launch, directory, job.Platform!))
            throw new ItchException(ItchFailure.TargetOccupied);
        // The helper may have exited after rename but before the destination directory was synced.
        LinuxFileSystemHelper.FlushDirectory(root.Path);
        root.Verify();
        return record;
    }

    internal static ItchLocalPackage? ReadPackage(StoreDirectoryDeletionHelper.DirectoryIdentity directory) =>
        ItchPackageTransfer.ReadRecord<ItchLocalPackage>(directory, Path.Combine(directory.Path, "package.json"));

    internal async Task<StoreDirectoryDeletionHelper.DirectoryIdentity> ExtractAsync(
        StoreDirectoryDeletionHelper.DirectoryIdentity root, StoreDirectoryDeletionHelper.DirectoryIdentity work,
        ItchLocalPackage package, CancellationToken ct)
    {
        var packagePath = Path.Combine(work.Path, "package");
        if (package.Length is <= 0 or > ItchPackageTransfer.MaxPackageBytes ||
            !ItchPackageTransfer.IsValidHash(package.Sha256))
            throw new ItchException(ItchFailure.InvalidPackage);

        using var source = new LinuxFileSystemHelper.DirectoryHandle(work.Path, work.Entry);
        var initial = source.ObserveFile("package") ?? throw new ItchException(ItchFailure.InvalidPackage);
        using var file = LinuxFileSystemHelper.OpenRegularFile(packagePath, FileMode.Open, FileAccess.Read, initial.Identity);
        if (file.Length != package.Length ||
            !Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)).Equals(package.Sha256, StringComparison.Ordinal) ||
            source.ObserveOpenedFile(file) != initial)
            throw new ItchException(ItchFailure.InvalidPackage);
        file.Position = 0;

        DeleteCandidate(root, work);
        root.Verify();
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        var name = $".extract-{job.Id:N}-{Guid.NewGuid():N}";
        using var child = parent.CreateChildDirectory(name);
        var candidate = new StoreDirectoryDeletionHelper.DirectoryIdentity(Path.Combine(root.Path, name), child.Identity);
        try
        {
            ItchPackageTransfer.WriteRecord(work, Path.Combine(work.Path, "candidate.json"), new Candidate(name, child.Identity.Inode));
            ItchPackageExtractor.Extract(file, candidate, ct);
            if (source.ObserveOpenedFile(file) != initial || source.ObserveFile("package") != initial)
                throw new ItchException(ItchFailure.InvalidPackage);
            return candidate;
        }
        catch
        {
            StoreDirectoryDeletionHelper.DeleteDirectoryTree(candidate, CancellationToken.None);
            throw;
        }
    }

    internal ItchInstallReceipt Publish(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity candidate, ItchLocalPackage package, ItchLaunchTarget launch)
    {
        if (!ItchLaunchTarget.IsSafe(launch, candidate, job.Platform!))
            throw new ItchException(ItchFailure.InvalidPackage);
        if (job.Platform == "linux")
        {
            var executable = Path.Combine(candidate.Path, launch.Path);
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(executable)!);
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, executable, singleLink: true);
            using var file = LinuxFileSystemHelper.OpenRegularFile(executable, FileMode.Open, FileAccess.Read, entry);
            File.SetUnixFileMode(file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            file.Flush(flushToDisk: true);
        }
        var receipt = new ItchInstallReceipt(job.Id, job.ItemId, job.StoreGameId!, Plan.UploadId, Plan.BuildId,
            job.Platform!, package.Sha256, launch);
        ItchPackageTransfer.WriteRecord(candidate, Path.Combine(candidate.Path, ItchPackageExtractor.ReceiptName), receipt);
        root.Verify();
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        try { parent.PublishNewDirectory(Path.GetFileName(candidate.Path), candidate.Entry, FinalName); }
        catch (IOException) when (parent.ReadEntry(FinalName, out _) != null)
        {
            throw new ItchException(ItchFailure.TargetOccupied);
        }
        parent.Flush();
        root.Verify();
        return receipt;
    }

    internal void InvalidatePackage(StoreDirectoryDeletionHelper.DirectoryIdentity work) =>
        DeleteWorkFiles(work, ["package.json", "partial.json"]);

    internal void DiscardCandidate(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work) => DeleteCandidate(root, work);

    private void DeleteCandidate(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work)
    {
        var entry = ItchPackageTransfer.ReadRecord<Candidate>(work, Path.Combine(work.Path, "candidate.json"));
        if (entry == null)
            return;
        var prefix = $".extract-{job.Id:N}-";
        if (!entry.Name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(entry.Name.AsSpan(prefix.Length), "N", out _))
            throw new ItchException(ItchFailure.Storage);
        var path = Path.Combine(root.Path, entry.Name);
        root.Verify();
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) is { } identity)
        {
            if (identity.Inode != entry.Inode)
                throw new ItchException(ItchFailure.TargetOccupied);
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, path);
            StoreDirectoryDeletionHelper.DeleteDirectoryTree(new(path, identity), CancellationToken.None);
        }
        LinuxFileSystemHelper.FlushDirectory(root.Path);
        DeleteWorkFiles(work, ["candidate.json"]);
    }
}
