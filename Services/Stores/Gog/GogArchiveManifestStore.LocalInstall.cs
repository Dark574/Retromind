using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.LocalInstall;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveLocalInstaller(LocalInstallerSource Source, string ProductId, string? BaseProductId,
    string Title, string Version, string? Language, bool ContentConfirmed, bool ProviderMatched, GogArchivePackageReceipt Receipt)
{
    internal GogArchiveInstallSelection? Family { get; init; }
    internal GogArchivePackageReceipt[] ParentGenerations { get; init; } = [];
}

internal sealed record GogArchiveInstallSelection(DownloadSettings Settings, GogArchivePackageReceipt Main,
    IReadOnlyList<GogArchiveLocalDlc> Dlcs);

internal sealed record GogArchiveLocalDlc(string Product, string Title, IReadOnlyList<GogArchiveLocalVariant> Variants);
internal sealed record GogArchiveLocalVariant(GogArchivePackageReceipt Receipt, string Version, bool Available);

internal sealed partial class GogArchiveManifestStore
{
    internal static string? LocalInstallEntry(GogArchivePackageReceipt receipt)
    {
        if (receipt.Pending != null || receipt.HasRemoval)
            return null;
        var entries = receipt.Files.Where(file => IsInstallerEntry(file.RelativePath)).Take(2).ToArray();
        return entries is [var entry] && (receipt.Platform == GogInstallPlatform.Windows) ==
            entry.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? entry.RelativePath : null;
    }

    internal Task<GogArchiveLocalInstaller> PrepareLocalInstallerAsync(DownloadSettings selection,
        GogArchivePackageReceipt selected, string title, string version, CancellationToken ct) => Task.Run(() =>
    {
        var entry = LocalInstallEntry(selected) ?? throw SourceChanged();
        using var prepared = ReadSource(selection, selected, ct);
        var path = Path.Combine(prepared.Root, selected.SourceDirectory, entry);
        var source = LocalInstallerSource.Inspect(path);
        var platform = selected.Platform == GogInstallPlatform.Windows ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux;
        if (source == null || source.Platform != platform || source.Stamp != prepared.Parts[entry])
            throw new IOException(GogArchiveStrings.Get("LocalInstall.Unsupported", "The selected archive entry is not a supported installer."));
        prepared.Verify();
        var binding = prepared.Binding;
        var parts = prepared.Parts;
        return new GogArchiveLocalInstaller(source with
        {
            AcquireLease = async token =>
            {
                var lease = ReadSource(selection, selected, token, binding, parts);
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    await VerifyLocalContentAsync(lease, selected, new(), buffer, token).ConfigureAwait(false);
                    return lease;
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
        }, selected.Assignment.ProductId, selected.Assignment.BaseProductId, title, version, selected.Language,
            prepared.ContentConfirmed, selected.Evidence == GogArchiveReceiptEvidence.Provider &&
            selected.Management == GogArchiveManagement.Confirmed, selected);
    }, ct);

    private ArchiveInstallerLease ReadSource(DownloadSettings selection, GogArchivePackageReceipt selected, CancellationToken ct,
        GogArchiveCheckBinding? expectedBinding = null, IReadOnlyDictionary<string, FileStamp>? expectedParts = null,
        GogArchiveManifestSnapshot? pinnedManifest = null, FileStamp? pinnedManifestStamp = null)
    {
        ct.ThrowIfCancellationRequested();
        var archive = Open(selection);
        FileStream? lease = null;
        DirectoryHandle? source = null;
        try
        {
            lease = archive.TryExistingLease(exclusive: false, out _) ??
                throw new IOException(GogArchiveStrings.Get("LocalInstall.Busy", "The archive is busy or unavailable. Try again when archive operations have finished."));
            var manifestStamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            var manifest = pinnedManifest ?? Read(archive, verifyDirectories: false);
            using var receiptDirectory = archive.OpenDirectory(selected.Assignment.RelativePath);
            var receiptStamp = receiptDirectory?.ObserveFile(selected.FileName);
            var receipt = FindReceipt(archive, selected.Assignment.RelativePath, selected.FileName);
            if (manifestStamp == null || pinnedManifest != null && manifestStamp != pinnedManifestStamp ||
                receiptStamp == null || receipt == null || receipt.HasRemoval ||
                CheckReceiptKey(receipt) != CheckReceiptKey(selected) ||
                pinnedManifest != null && LocalInstallBinding(receipt) != LocalInstallBinding(selected) ||
                manifest.Assignments.FirstOrDefault(item => SameBinding(item, receipt.Assignment)) is not { } assignment ||
                !IncludesInstaller(manifest.Assignments, assignment, receipt.SourceDirectory,
                    receipt.Files.Select(part => part.RelativePath)))
                throw SourceChanged();

            var binding = ObserveCheckBinding(archive);
            if (expectedBinding != null && binding != expectedBinding)
                throw SourceChanged();
            source = archive.OpenDirectory(receipt.SourceDirectory) ?? throw SourceChanged();
            var allowRemount = binding.FileSystem != null;
            if (receipt.SourceIdentity is { } recorded &&
                !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(recorded, source.Identity, allowRemount))
                throw SourceChanged();

            var parts = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
            foreach (var part in receipt.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (source.ObserveFile(part.RelativePath) is not { } stamp || !ReadableMode(stamp) ||
                    !part.RecordedFileIdentity.MatchesArchiveObservation(stamp, allowRemount) ||
                    expectedParts != null && (!expectedParts.TryGetValue(part.RelativePath, out var expected) || expected != stamp))
                    throw SourceChanged();
                parts.Add(part.RelativePath, stamp);
            }

            var check = checks?.ReadContent(GogArchiveTarget.Capture(selection), assignment.ProductId, receipt.GenerationId);
            var confirmed = false;
            if (check is { Binding: { } previous, Parts: { Length: > 0 } checkedParts } &&
                check.AttemptedAt <= DateTimeOffset.UtcNow && check.ReceiptKey == CheckReceiptKey(receipt) &&
                binding.Continues(previous) && check.Directory == binding.InPreviousMount(source.Identity, previous))
            {
                bool Matches(GogArchiveCheckPart part) => parts.TryGetValue(part.Name, out var stamp) &&
                    binding.Matches(stamp, part.Stamp, previous);
                if (checkedParts.Any(part => part.Finding == GogArchiveIntegrityFinding.Damaged && Matches(part)))
                    throw new IOException(GogArchiveStrings.Get("LocalInstall.Damaged", "The existing integrity check found a damaged installer file."));
                confirmed = check.Status == GogArchiveIntegrityStatus.Complete && check.SucceededAt == check.AttemptedAt &&
                    checkedParts.Length == parts.Count && checkedParts.All(part => part.Finding == GogArchiveIntegrityFinding.Match && Matches(part));
            }

            var result = new ArchiveInstallerLease(archive, lease, source, receipt.SourceDirectory, manifestStamp.Value,
                receipt.Assignment.RelativePath, receipt.FileName, receiptStamp.Value, binding, parts, confirmed);
            result.Verify();
            return result;
        }
        catch
        {
            source?.Dispose();
            lease?.Dispose();
            archive.Dispose();
            throw;
        }
    }

    internal static GogPreparedInstallComponent CaptureLocalArchiveComponent(GogArchivePackageReceipt receipt, string title,
        string version) => new(receipt.Assignment.ProductId, GogInstallerArchive.GetPlatformName(receipt.Platform),
        receipt.PackageRevision, receipt.PayloadRevision,
        Archive: new(receipt.ArchiveId, receipt.GenerationId, LocalInstallBinding(receipt), receipt.SourceDirectory),
        Parent: receipt.Assignment.BaseProductId, Title: new string(title.Where(ch => !char.IsControl(ch)).Take(160).ToArray()),
        ArchiveVersion: new string(version.Where(ch => !char.IsControl(ch)).Take(256).ToArray()),
        ArchiveBytes: receipt.Files.Sum(part => part.Size));

    private static string LocalInstallBinding(GogArchivePackageReceipt receipt) => CheckKey(new
    {
        Source = CheckReceiptKey(receipt), receipt.Assignment.RelativePath, receipt.Platform, receipt.Language, receipt.GroupId,
        receipt.PackageRevision, receipt.PayloadRevision, receipt.Evidence, receipt.VersionLabel
    });

    internal static GogInstallerPackage LocalArchivePackage(GogArchivePackageReceipt receipt) => PackageFromPreparedReceipt(receipt);

    internal async Task<LocalArchiveInstallSources> OpenLocalArchiveFamilyAsync(DownloadSettings selection,
        GogPreparedInstallPlan plan, IReadOnlyList<GogPreparedInstallComponent> parts, CancellationToken ct)
    {
        using var archive = Open(selection);
        using var gate = archive.TryExistingLease(exclusive: false, out _) ?? throw SourceChanged();
        var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
        var manifest = Read(archive, verifyDirectories: false);
        var assignments = manifest.Assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
        var result = new LocalArchiveInstallSources();
        var verified = new Dictionary<(string Path, FileStamp Stamp), string>();
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            var main = plan.IsStandaloneDlc ? null : Resolve(plan.Base);
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var receipt = part.Product == plan.Base.Product && main != null ? main : Resolve(part);
                    if (plan.IsStandaloneDlc ? !GogArchiveDlcChoice.MatchesLanguage(plan.Local!.ParentLanguage, receipt) :
                        part != plan.Base && GogArchiveDlcChoice.Classify(main!, receipt, available: true, preparedTogether: false)
                            != GogArchiveDlcStatus.Unknown)
                        throw SourceChanged();
                    var entry = LocalInstallEntry(receipt) ?? throw SourceChanged();
                    var lease = ReadSource(selection, receipt, ct, pinnedManifest: manifest, pinnedManifestStamp: stamp);
                    try
                    {
                        await VerifyLocalContentAsync(lease, receipt, verified, buffer, ct).ConfigureAwait(false);
                        var installer = LocalInstallerSource.Inspect(Path.Combine(lease.Root, receipt.SourceDirectory, entry));
                        if (installer == null || !LocalGameInstaller.CanRunArchiveEntry(installer) || installer.Stamp != lease.Parts[entry] ||
                            (installer.Platform == LocalInstallPlatform.Windows) != (receipt.Platform == GogInstallPlatform.Windows))
                            throw SourceChanged();
                        lease.Verify();
                        result.Add(part.Product, receipt, installer, lease);
                    }
                    catch
                    {
                        lease.Dispose();
                        throw;
                    }
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    throw new GogLocalArchiveSourceException(part.Product, ex);
                }
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        GogArchivePackageReceipt Resolve(GogPreparedInstallComponent part)
        {
            if (part.Archive is not { } expected || expected.Archive != archive.Id ||
                !assignments.TryGetValue(part.Product, out var assignment) ||
                FindReceipt(archive, assignment.RelativePath, GogArchivePackageReceipt.Prefix + expected.Generation + ".json") is not { } receipt ||
                receipt.SourceDirectory != expected.Directory || LocalInstallBinding(receipt) != expected.Binding ||
                receipt.Assignment.BaseProductId != part.Parent || receipt.PayloadRevision != part.Payload ||
                receipt.PackageRevision != part.Revision || GogInstallerArchive.GetPlatformName(receipt.Platform) != part.Platform)
                throw new GogLocalArchiveSourceException(part.Product, SourceChanged());
            return receipt;
        }
    }

    private static async Task VerifyLocalContentAsync(ArchiveInstallerLease lease, GogArchivePackageReceipt receipt,
        Dictionary<(string Path, FileStamp Stamp), string> verified, byte[] buffer, CancellationToken ct)
    {
        if (!lease.ContentConfirmed)
            foreach (var file in receipt.Files)
            {
                var key = (Path.Combine(lease.Root, receipt.SourceDirectory, file.RelativePath), lease.Parts[file.RelativePath]);
                if (!verified.TryGetValue(key, out var sha256))
                {
                    sha256 = await lease.ReadDigestAsync(file.RelativePath, buffer, ct).ConfigureAwait(false);
                    verified.Add(key, sha256);
                }
                if (!string.Equals(sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw SourceChanged();
            }
        lease.Verify();
    }

    private static IOException SourceChanged() => new(GogArchiveStrings.Get("LocalInstall.Changed",
        "The selected installer is incomplete or has changed. Check it in the archive and select it again."));

    private sealed class ArchiveInstallerLease(Archive archive, FileStream lease, DirectoryHandle source, string directory,
        FileStamp manifest, string receiptDirectory, string receiptName, FileStamp receipt,
        GogArchiveCheckBinding binding, IReadOnlyDictionary<string, FileStamp> parts, bool confirmed)
        : LocalInstallerLease
    {
        internal override string Root => archive.Root;
        internal GogArchiveCheckBinding Binding => binding;
        internal IReadOnlyDictionary<string, FileStamp> Parts => parts;
        internal bool ContentConfirmed => confirmed;

        internal GogStagingArchiveProof CapturePublicationProof(GogArchiveVolume volume, GogArchivePackageReceipt package,
            string payload, CancellationToken ct)
        {
            // ReadSource has already checked the complete recorded observations. Only a managed
            // durable publication with complete stamps (or a current content check) can release staging.
            if (!IsManagedPublishedGeneration(package) || !ContentConfirmed &&
                (package.SchemaVersion != GogArchivePackageReceipt.PublicationSchema ||
                    package.Files.Any(part => !part.RecordedFileIdentity.HasMode)))
                throw SourceChanged();
            Verify();
            using var metadata = archive.OpenDirectory(receiptDirectory) ?? throw SourceChanged();
            using var input = metadata.OpenRegularFile(receiptName, FileMode.Open, FileAccess.Read, receipt.Identity, out _);
            if (metadata.ObserveOpenedFile(input) != receipt)
                throw SourceChanged();
            GogArchivePublication.FlushFile(input, receiptName, null);
            GogArchivePublication.FlushDirectories(Path.Combine(archive.Root, directory), source.Identity, ct, volume: volume);
            metadata.Flush();
            Verify();
            return new(Path.Combine(archive.Root, directory), source.Identity, package.PackageRevision, payload,
                parts, volume, Path.Combine(archive.Root, receiptDirectory, receiptName), receipt);
        }

        internal async Task<string> ReadDigestAsync(string name, byte[] buffer, CancellationToken ct)
        {
            var expected = parts[name];
            using var stream = source.OpenRegularFile(name, FileMode.Open, FileAccess.Read, expected.Identity, out _);
            if (source.ObserveOpenedFile(stream) != expected)
                throw SourceChanged();
            var digest = await ReadFileDigestsAsync(stream, expected.Size, buffer, _ => { }, ct, includeMd5: false).ConfigureAwait(false);
            return digest != null && source.ObserveOpenedFile(stream) == expected ? digest.Value.Sha256 : throw SourceChanged();
        }

        internal override void Verify()
        {
            archive.VerifyLease();
            using var marker = archive.OpenDirectory(receiptDirectory);
            if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifest ||
                marker?.ObserveFile(receiptName) != receipt ||
                archive.FindDirectory(directory) != source.Identity ||
                parts.Any(part => source.ObserveFile(part.Key) != part.Value))
                throw SourceChanged();
        }

        public override void Dispose()
        {
            source.Dispose();
            lease.Dispose();
            archive.Dispose();
        }
    }
}

internal sealed class GogLocalArchiveSourceException(string product, Exception inner) : IOException(inner.Message, inner)
{
    internal string Product { get; } = product;
}

internal sealed class LocalArchiveInstallSources : IDisposable
{
    private readonly Dictionary<string, (GogArchivePackageReceipt Receipt, LocalInstallerSource Source, LocalInstallerLease Lease)> _sources = new();

    internal void Add(string id, GogArchivePackageReceipt receipt, LocalInstallerSource source, LocalInstallerLease lease) =>
        _sources.Add(id, (receipt, source, lease));

    internal (GogArchivePackageReceipt Receipt, LocalInstallerSource Source, LocalInstallerLease Lease) this[string id] => _sources[id];

    internal void Verify()
    {
        foreach (var (id, value) in _sources)
            try { value.Lease.Verify(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new GogLocalArchiveSourceException(id, ex); }
    }

    public void Dispose()
    {
        foreach (var value in _sources.Values)
            value.Lease.Dispose();
    }
}
