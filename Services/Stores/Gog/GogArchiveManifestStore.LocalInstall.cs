using System;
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
    string Title, string Version, string? Language, bool ContentConfirmed, bool ProviderMatched);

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
            AcquireLease = token => ReadSource(selection, selected, token, binding, parts)
        }, selected.Assignment.ProductId, selected.Assignment.BaseProductId, title, version, selected.Language,
            prepared.ContentConfirmed, selected.Evidence == GogArchiveReceiptEvidence.Provider &&
            selected.Management == GogArchiveManagement.Confirmed);
    }, ct);

    private ArchiveInstallerLease ReadSource(DownloadSettings selection, GogArchivePackageReceipt selected, CancellationToken ct,
        GogArchiveCheckBinding? expectedBinding = null, IReadOnlyDictionary<string, FileStamp>? expectedParts = null)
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
            var manifest = Read(archive, verifyDirectories: false);
            using var receiptDirectory = archive.OpenDirectory(selected.Assignment.RelativePath);
            var receiptStamp = receiptDirectory?.ObserveFile(selected.FileName);
            var receipt = FindReceipt(archive, selected.Assignment.RelativePath, selected.FileName);
            if (manifestStamp == null || receiptStamp == null || receipt == null || receipt.HasRemoval ||
                CheckReceiptKey(receipt) != CheckReceiptKey(selected) ||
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
