using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal enum ItchPackageOrigin { Provider, ManualFile, ExternalDownload }

internal sealed record ItchInstallReceipt(Guid Job, string Item, string? Game, long? Upload, long? Build, string Platform,
    string Sha256, ItchLaunchTarget Launch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ItchPackageOrigin PackageOrigin = ItchPackageOrigin.Provider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchInstalledUpload? InstalledUpload = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Version = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FilesSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ArchiveGeneration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Product = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProviderVersion = null)
{
    internal string ProductKey => Product ?? Game ?? "";
}

internal sealed record ItchExtractedTree(StoreDirectoryDeletionHelper.DirectoryIdentity Directory,
    Dictionary<string, ItchOriginalEntry> Originals);

internal sealed partial class ItchInstallation(string dataRoot, DownloadJob job)
{
    internal string FinalName => Path.GetFileName(StoredPath);
    internal string StoredPath => Plan.GetInstallPath(ProductKey);
    internal string? Platform => job.Platform;
    internal string ProductKey => job.StoreGameId!;
    internal long? GameId => ItchArchiveMetadata.ProviderId(ProductKey);
    internal ItchDownloadPlan Plan => job.Itch!;
    private ItchPackageOrigin PackageOrigin => Plan switch
    {
        { ExternalDownload: true } or { ArchivedSource.Origin: ItchArchiveOrigin.External } => ItchPackageOrigin.ExternalDownload,
        { LocalSource: not null } or { ArchivedSource.Origin: ItchArchiveOrigin.Manual } => ItchPackageOrigin.ManualFile,
        _ => ItchPackageOrigin.Provider
    };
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
        var record = ReadReceipt(directory);
        if (Plan.Replacement is { } previous && IsPrevious(record, previous, directory))
            return null;
        if (record == null || record.Job != job.Id || record.Item != job.ItemId || record.ProductKey != job.StoreGameId ||
            record.Upload != Plan.UploadId || record.Build != Plan.BuildId || record.Platform != job.Platform || record.PackageOrigin != PackageOrigin ||
            (Plan.Archive == null && record.ArchiveGeneration != Plan.ArchivedSource?.Generation || record.ArchiveGeneration == Guid.Empty) ||
            Plan.ArchivedSource is { } source && record.Sha256 != source.Sha256 ||
            !ItchPackageTransfer.IsValidHash(record.Sha256) || record.Launch == null ||
            !ItchLaunchTarget.IsSafe(record.Launch, directory, job.Platform!))
            throw new ItchException(ItchFailure.TargetOccupied);
        if (Plan.Replacement != null)
        {
            try { _ = ItchOriginalFiles.Read(directory, record); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ItchException)
            {
                throw new ItchException(ItchFailure.ItchCommitPending);
            }
        }
        // The helper may have exited after rename but before the destination directory was synced.
        LinuxFileSystemHelper.FlushDirectory(root.Path);
        root.Verify();
        return record;
    }

    internal static ItchLocalPackage? ReadPackage(StoreDirectoryDeletionHelper.DirectoryIdentity directory) =>
        ItchPackageTransfer.ReadRecord<ItchLocalPackage>(directory, Path.Combine(directory.Path, "package.json"), ItchPackageTransfer.MaxPackageRecordBytes);

    internal ItchPackageFile OpenPackage(StoreDirectoryDeletionHelper.DirectoryIdentity work) =>
        Plan.LocalSource?.Open(dataRoot) ?? ItchPackageFile.Open(work, "package");

    internal static ItchInstallReceipt? ReadReceipt(StoreDirectoryDeletionHelper.DirectoryIdentity directory) =>
        ItchPackageTransfer.ReadRecord<ItchInstallReceipt>(directory, Path.Combine(directory.Path, ItchPackageExtractor.ReceiptName), ItchPackageTransfer.MaxPackageRecordBytes);

    private bool IsPrevious(ItchInstallReceipt? record, ItchReplacement previous,
        StoreDirectoryDeletionHelper.DirectoryIdentity directory) => record != null &&
        record.Job == previous.PreviousJob && record.Item == job.ItemId && record.ProductKey == job.StoreGameId &&
        record.Sha256 == previous.PreviousSha256 && record.Upload == previous.Upload && record.Build == previous.Build &&
        record.Platform == job.Platform && record.InstalledUpload?.Channel == previous.Channel && directory.Entry.Inode == previous.Inode;

    internal ItchExtractedTree Extract(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work, ItchPackageFile source, CancellationToken ct)
    {
        source.Verify();
        DeleteCandidate(root, work);
        root.Verify();
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        var name = $".extract-{job.Id:N}-{Guid.NewGuid():N}";
        using var child = parent.CreateChildDirectory(name);
        var candidate = new StoreDirectoryDeletionHelper.DirectoryIdentity(Path.Combine(root.Path, name), child.Identity);
        try
        {
            ItchPackageTransfer.WriteRecord(work, Path.Combine(work.Path, "candidate.json"), new Candidate(name, child.Identity.Inode));
            var originals = ItchPackageExtractor.Extract(source.Stream, candidate, ct);
            source.Verify();
            return new(candidate, originals);
        }
        catch
        {
            StoreDirectoryDeletionHelper.DeleteDirectoryTree(candidate, CancellationToken.None);
            source.Verify();
            throw;
        }
    }

    internal ItchInstallReceipt Publish(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        ItchExtractedTree extracted, ItchLocalPackage package, ItchLaunchTarget launch,
        ItchPackageFile? source = null)
    {
        var candidate = extracted.Directory;
        var receipt = WriteReceipt(extracted, package, launch);
        root.Verify();
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        source?.Verify();
        try { parent.PublishNewDirectory(Path.GetFileName(candidate.Path), candidate.Entry, FinalName); }
        catch (IOException) when (parent.ReadEntry(FinalName, out _) != null)
        {
            throw new ItchException(ItchFailure.TargetOccupied);
        }
        parent.Flush();
        root.Verify();
        return receipt;
    }

    private ItchInstallReceipt WriteReceipt(ItchExtractedTree extracted, ItchLocalPackage package, ItchLaunchTarget launch)
    {
        var candidate = extracted.Directory;
        if (!ItchLaunchTarget.IsSafe(launch, candidate, job.Platform!))
            throw new ItchException(ItchFailure.InvalidPackage);
        if (!launch.Browser && job.Platform == "linux" && extracted.Originals.TryGetValue(launch.Path, out var original))
        {
            var executable = Path.Combine(candidate.Path, launch.Path);
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(executable)!);
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, executable, singleLink: true);
            using var file = LinuxFileSystemHelper.OpenRegularFile(executable, FileMode.Open, FileAccess.Read, entry);
            File.SetUnixFileMode(file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            extracted.Originals[launch.Path] = original with { Mode = File.GetUnixFileMode(file.SafeFileHandle) };
            file.Flush(flushToDisk: true);
        }
        var receipt = new ItchInstallReceipt(job.Id, job.ItemId, GameId?.ToString(CultureInfo.InvariantCulture), Plan.UploadId, Plan.BuildId,
            job.Platform!, package.Sha256, launch, PackageOrigin,
            PackageOrigin == ItchPackageOrigin.Provider ? package.InstalledUpload :
                Plan.Replacement?.Channel is { } channel ? new(channel, null, 0, null, null) : null,
            ItchOriginalFiles.Version, ItchOriginalFiles.Write(candidate, extracted.Originals.Values), package.ArchiveGeneration ?? Plan.ArchivedSource?.Generation,
            Product: ItchArchiveMetadata.IsLocalProduct(ProductKey) ? ProductKey : null,
            DisplayVersion: package.ArchiveGeneration != null ? package.DisplayVersion : Plan.ArchivedSource?.DisplayVersion ?? package.DisplayVersion,
            ProviderVersion: Plan.ArchivedSource?.ProviderVersion ?? package.ArchiveEvidence?.Offer.Version);
        ItchPackageTransfer.WriteRecord(candidate, Path.Combine(candidate.Path, ItchPackageExtractor.ReceiptName), receipt, ItchPackageTransfer.MaxPackageRecordBytes);
        return receipt;
    }

    internal void InvalidatePackage(StoreDirectoryDeletionHelper.DirectoryIdentity work) =>
        DeleteWorkFiles(work, ["package.json", "partial.json"]);

    internal void DiscardCandidate(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work) => DeleteCandidate(root, work);

    private void DeleteCandidate(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity work)
    {
        if (Plan.Replacement != null && KeepOrReleaseExchangedTree(root, work, committedCleanup: false))
            return;
        var entry = ItchPackageTransfer.ReadRecord<Candidate>(work, Path.Combine(work.Path, "candidate.json"));
        if (entry == null)
        {
            if (Plan.Replacement != null)
                DeleteWorkFiles(work, [RetiredName]);
            return;
        }
        var prefix = $".extract-{job.Id:N}-";
        if (entry.Name == null || entry.Inode == 0 || !entry.Name.StartsWith(prefix, StringComparison.Ordinal) ||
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
        DeleteWorkFiles(work, ["candidate.json", RetiredName]);
    }
}
