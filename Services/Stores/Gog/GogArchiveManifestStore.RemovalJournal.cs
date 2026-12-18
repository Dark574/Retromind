using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogRemovalJournal(GogArchivePackageReceipt Receipt, ArchiveRemovalSnapshot Snapshot,
    ImmutableArray<ArchiveRemovalFile> Selection, RemovalProgress Progress);

internal sealed partial class GogArchiveManifestStore
{
    // One atomic commit point. Older clients see UnsupportedVersion (never a missing
    // manifest with a restorable backup). Only the inventory and resume path opt in.
    private sealed record RemovingManifest(int SchemaVersion, GogArchiveManifest Manifest,
        GogRemovalJournal Journal, string Checksum);

    private static readonly JsonSerializerOptions RemovalJson = new(JsonOptions) { WriteIndented = false };

    private static byte[] EncodeRemoval(GogArchiveManifest manifest, GogRemovalJournal? journal)
    {
        manifest = manifest with { Removal = null };
        var bytes = journal == null ? JsonSerializer.SerializeToUtf8Bytes(manifest, RemovalJson) :
            JsonSerializer.SerializeToUtf8Bytes(new RemovingManifest(GogArchiveManifest.RemovingSchema,
                manifest, journal, DecisionHash(new { manifest, journal })), RemovalJson);
        if (bytes.Length > MaxManifestBytes) throw new IOException("Archive manifest size limit reached.");
        return bytes;
    }

    private static DocumentRead? ReadRemoval(byte[] bytes, Archive archive, bool verifyDirectories)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<RemovingManifest>(bytes, RemovalJson);
            if (envelope is not { SchemaVersion: GogArchiveManifest.RemovingSchema,
                    Manifest: { SchemaVersion: GogArchiveManifest.CurrentSchema, Assignments.IsDefault: false } manifest,
                    Journal: { Snapshot: not null, Receipt: { Assignment: not null } receipt,
                        Progress: { Parts.IsDefault: false } progress, Selection.IsDefaultOrEmpty: false } journal } ||
                manifest.ArchiveId != archive.Id || progress.Operation == Guid.Empty || !Enum.IsDefined(progress.Phase) ||
                !ValidateReceipt(receipt, archive.Id, receipt.Assignment.RelativePath, receipt.FileName) ||
                Validate(verifyDirectories ? archive : null, manifest) != GogArchiveManifestStatus.Ready ||
                journal.Selection.Length != receipt.Files.Length || journal.Selection.Any(f => f == null) ||
                progress.Parts.Any(p => p == null || !Enum.IsDefined(p.State)) ||
                !journal.Selection.Where(f => f.Exclusive).Select(f => f.Name).SequenceEqual(progress.Parts.Select(p => p.Name)) ||
                envelope.Checksum != DecisionHash(new { manifest, journal })) return null;
            return new(GogArchiveManifestStatus.Ready, manifest with { Removal = journal });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    internal sealed partial class RemovalIndex
    {
        private static (ArchiveRemovalPlan, GogRemovalJournal) Resume(Archive archive, DirectoryHandle source,
            ArchiveRemovalPlan plan, GogArchivePackageReceipt receipt, GogRemovalJournal journal)
        {
            var now = plan.Snapshot!;
            var then = journal.Snapshot;
            var progress = journal.Progress;
            var binding = now.FileSystem != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
            Require(now.FileSystem == then.FileSystem && (binding == ArchiveBinding.Remounted || now.Mount == then.Mount) &&
                ArchiveFileEvidence.SameEntry(then.Root, now.Root, binding) &&
                ArchiveFileEvidence.SameEntry(then.Parent.Identity, source.Identity, binding) &&
                Same(then.Receipt, now.Receipt) && DecisionHash(receipt) == DecisionHash(journal.Receipt) &&
                (progress.Phase == RemovalPhase.Metadata ||
                    Same(then.Decisions, now.Decisions) && Same(then.Authority, now.Authority)));

            var location = archive.Directory.ReadEntry(progress.Folder, out _);
            Require(location == null ? progress.Phase is RemovalPhase.Metadata or RemovalPhase.Returning :
                ArchiveFileEvidence.SameEntry(progress.Workspace, location.Value, binding));
            using var work = location == null ? null : archive.Directory.OpenChildDirectory(progress.Folder, location.Value);
            var returning = progress.Phase == RemovalPhase.Returning;
            var expected = 0;
            var parts = progress.Parts.ToBuilder();
            var files = plan.Files.ToBuilder();
            var j = 0;
            for (var i = 0; i < files.Count; i++)
            {
                var old = journal.Selection[i];
                var current = files[i];
                Require(old.Name == current.Name && old.Recorded == current.Recorded &&
                    old.EntryPoint == current.EntryPoint && old.OtherOwners == current.OtherOwners);
                if (!old.Exclusive)
                {
                    Require(Same(old.Current, current.Current));
                    continue;
                }

                var part = parts[j];
                Require(Same(old.Current, part.Original) && old.Current != null &&
                    ArchiveFileEvidence.SameEntry(old.Recorded.Stamp.Identity, part.Original.Identity, binding));
                var original = OnMount(part.Original);
                var captured = work?.ObserveFile(part.Name, out _);
                if (part.State == RemovalStep.Removed)
                {
                    Require(current.Current == null && captured == null && part.Captured != null);
                }
                else if (captured != null)
                {
                    Require(current.Current == null && part.State != RemovalStep.Pending &&
                        SameAfterMove(original, captured.Value) &&
                        (part.State == RemovalStep.Moving || Same(part.Captured, captured)));
                    if (part.State == RemovalStep.Moving)
                    {
                        // Only the rename may change ctime. Exclude reuse of an inode after a crash.
                        work!.ObserveFile(part.Name, out var birth);
                        Require(birth.HasValue && birth.Value.CompareTo((original.ChangeSeconds, original.ChangeNanoseconds)) <= 0);
                    }
                    expected++;
                    part = part with { State = RemovalStep.Captured, Captured = captured };
                    files[i] = old with { Current = captured };
                }
                else if (part.State == RemovalStep.Deleting && current.Current == null &&
                    progress.Phase is RemovalPhase.Deleting or RemovalPhase.Returning)
                {
                    // ENOENT after DeletePending is NOT a successful unlink. The only
                    // available operation will return survivors without removing a receipt.
                    returning = true;
                }
                else if (progress.Phase == RemovalPhase.Returning && current.Current is { } returned &&
                    SameAfterMove(original, returned))
                {
                    part = part with { State = RemovalStep.Pending, Captured = null };
                }
                else
                {
                    Require(progress.Phase == RemovalPhase.Confirmed && part.State is RemovalStep.Pending or RemovalStep.Moving &&
                        current.Current == original);
                    part = part with { State = RemovalStep.Pending };
                }
                parts[j++] = part with { Original = original };
            }
            Require((work?.EnumerateNames().Count() ?? 0) == expected &&
                (progress.Phase != RemovalPhase.Metadata || parts.All(p => p.State == RemovalStep.Removed)));
            progress = progress with { Workspace = location ?? progress.Workspace, Parts = parts.ToImmutable() };
            return (plan with { Block = returning ? ArchiveRemovalBlock.Uncertain : ArchiveRemovalBlock.None,
                CanReturn = returning, Operation = progress.Operation,
                Files = files.ToImmutable(), Removed = parts.Count(p => p.State == RemovalStep.Removed) },
                journal with { Progress = progress });

            FileStamp OnMount(FileStamp stamp) => stamp with { Identity = stamp.Identity with { MountId = source.Identity.MountId } };
            bool Same(FileStamp? saved, FileStamp? actual) => saved == null ? actual == null :
                actual != null && new ArchiveFileEvidence(saved.Value, true).Matches(actual.Value, binding);
        }
    }
}
