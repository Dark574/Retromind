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

internal sealed class ItchInstallation(string dataRoot, DownloadJob job)
{
    internal string FinalName => "game-" + GameId.ToString(CultureInfo.InvariantCulture);
    internal string RelativePath => $"{ItchDownloadPlan.RelativeRoot}/{FinalName}";
    internal long GameId { get; } = long.Parse(job.StoreGameId!, CultureInfo.InvariantCulture);
    internal ItchDownloadPlan Plan => job.Itch!;
    private string WorkName => $".download-{job.Id:N}";
    private sealed record WorkOwner(Guid Job);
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
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) == null)
            return null;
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

    internal StoreDirectoryDeletionHelper.DirectoryIdentity OpenWork(StoreDirectoryDeletionHelper.DirectoryIdentity root)
    {
        var path = Path.Combine(root.Path, WorkName);
        var directory = TryOpenWork(root);
        if (directory != null)
            return directory.Value;

        using var rootHandle = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        using var child = rootHandle.CreateChildDirectory(WorkName);
        var created = new StoreDirectoryDeletionHelper.DirectoryIdentity(path, child.Identity);
        ItchPackageTransfer.WriteRecord(created, Path.Combine(path, "owner.json"), new WorkOwner(job.Id));
        rootHandle.Flush();
        return created;
    }

    private StoreDirectoryDeletionHelper.DirectoryIdentity? TryOpenWork(StoreDirectoryDeletionHelper.DirectoryIdentity root)
    {
        root.Verify();
        var path = Path.Combine(root.Path, WorkName);
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) == null)
            return null;
        StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, path);
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        if (ItchPackageTransfer.ReadRecord<WorkOwner>(directory, Path.Combine(path, "owner.json"))?.Job != job.Id)
            throw new ItchException(ItchFailure.TargetOccupied);
        return directory;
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
        parent.PublishNewDirectory(Path.GetFileName(candidate.Path), candidate.Entry, FinalName);
        parent.Flush();
        root.Verify();
        return receipt;
    }

    internal void DiscardPackage(StoreDirectoryDeletionHelper.DirectoryIdentity work)
    {
        foreach (var name in new[] { "package.json", "partial.json", "package" })
        {
            var path = Path.Combine(work.Path, name);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(work, path, singleLink: true) != null)
                LinuxFileSystemHelper.Unlink(path);
        }
        LinuxFileSystemHelper.FlushDirectory(work.Path);
    }

    internal void DiscardCandidate(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work) => DeleteCandidate(root, work);

    internal void ReleaseAfterLibrarySave()
    {
        var root = Target();
        if (Recover(root) == null || TryOpenWork(root) is not { } work)
            return;
        DeleteCandidate(root, work);
        StoreDirectoryDeletionHelper.DeleteDirectoryTree(work, CancellationToken.None);
        LinuxFileSystemHelper.FlushDirectory(root.Path);
    }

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
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) is not { } identity)
            return;

        if (identity.Inode != entry.Inode)
            throw new ItchException(ItchFailure.TargetOccupied);
        StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, path);
        StoreDirectoryDeletionHelper.DeleteDirectoryTree(new(path, identity), CancellationToken.None);
    }
}
