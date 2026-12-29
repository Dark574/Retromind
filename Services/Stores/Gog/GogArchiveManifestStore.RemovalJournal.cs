using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;

namespace Retromind.Services.Stores.Gog;

// An explicit local choice can exist without a provider receipt. Keep only the
// manifest binding and the confirmed file observations in the existing journal.
internal sealed record GogRemovalBinding(string Product, GogArchiveInstallerReference Installer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DamagedReceipt = null)
{
    internal string Key => Product + "/" + Path.Combine(Installer.Directory, Installer.FileName);
}

internal sealed record GogRemovalJournal(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogArchivePackageReceipt? Receipt,
    ArchiveRemovalSnapshot Snapshot, ImmutableArray<ArchiveRemovalFile> Selection, RemovalProgress Progress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogRemovalBinding? Binding = null)
{
    internal string Product => Receipt?.Assignment.ProductId ?? Binding!.Product;
    internal string Package => Receipt?.GenerationId ?? Binding!.Key;
    internal string Directory => Receipt?.SourceDirectory ?? Binding!.Installer.Directory;
}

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
                    Journal: { Snapshot: not null,
                        Progress: { Parts.IsDefault: false } progress, Selection.IsDefaultOrEmpty: false } journal } ||
                manifest.ArchiveId != archive.Id || progress.Operation == Guid.Empty || !Enum.IsDefined(progress.Phase) ||
                !ValidRemovalSelection(manifest, journal, archive.Id) ||
                Validate(verifyDirectories ? archive : null, manifest) != GogArchiveManifestStatus.Ready ||
                journal.Selection.Any(f => f == null) ||
                progress.Parts.Any(p => p == null || !Enum.IsDefined(p.State)) ||
                !journal.Selection.Where(f => f.Exclusive).Select(f => f.Name).SequenceEqual(progress.Parts.Select(p => p.Name)) ||
                envelope.Checksum != DecisionHash(new { manifest, journal })) return null;
            return new(GogArchiveManifestStatus.Ready, manifest with { Removal = journal });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static bool ValidRemovalSelection(GogArchiveManifest manifest, GogRemovalJournal journal, string archiveId)
    {
        if (journal.Receipt is { } receipt)
            return journal.Binding == null && receipt.Assignment != null &&
                GogArchiveReceiptValidator.Validate(receipt, archiveId, receipt.Assignment.RelativePath, receipt.FileName) &&
                journal.Selection.Length == receipt.Files.Length &&
                journal.Selection.Select(file => file?.Name).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(receipt.Files.Select(part => part.RelativePath));
        if (journal.Binding is not { Installer: { } installer } binding ||
            !IsRelativeDirectory(installer.Directory) || !IsInstallerEntry(installer.FileName) ||
            !IsReceiptPart(installer.FileName) ||
            manifest.Assignments.SingleOrDefault(a => a.ProductId == binding.Product) is not { } assignment ||
            !ContainsDirectory(assignment.RelativePath, installer.Directory) ||
            binding.DamagedReceipt is { } damaged && (!IsReceiptName(damaged) ||
                damaged.Length != GogArchivePackageReceipt.Prefix.Length + 64 + 5 ||
                !IsHex(damaged.Substring(GogArchivePackageReceipt.Prefix.Length, 64), 64)) ||
            !assignment.HasDirectoryScope && !assignment.BoundInstallers.Contains(installer)) return false;
        var entries = GogArchiveInstallerParts.IndexEntryPoints([installer.FileName]);
        return journal.Selection.All(file => file != null && IsReceiptPart(file.Name) &&
                (file.EntryPoint ? file.Name == installer.FileName :
                    GogArchiveInstallerParts.IsWindowsEntry(installer.FileName) && GogArchiveInstallerParts.IsPart(file.Name) &&
                    GogArchiveInstallerParts.NameOwners(entries, file.Name).Length == 1)) &&
            journal.Selection.Count(file => file.EntryPoint) == 1 &&
            journal.Selection.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == journal.Selection.Length;
    }

    internal sealed partial class RemovalIndex
    {
        private static (ArchiveRemovalPlan, GogRemovalJournal) Resume(Archive archive, DirectoryHandle source,
            ArchiveRemovalPlan plan, GogArchivePackageReceipt? receipt, GogRemovalJournal journal)
        {
            var now = plan.Snapshot!;
            var then = journal.Snapshot;
            var progress = journal.Progress;
            var binding = now.FileSystem != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
            Require(now.SourceMissing == then.SourceMissing && now.FileSystem == then.FileSystem && (binding == ArchiveBinding.Remounted || now.Mount == then.Mount) &&
                ArchiveFileEvidence.SameEntry(then.Root, now.Root, binding) &&
                ArchiveFileEvidence.SameEntry(then.Parent.Identity, source.Identity, binding) &&
                Same(then.Receipt, now.Receipt) && journal.Package == plan.Key.Package &&
                journal.Product == plan.Key.Product && (receipt == null ? journal.Receipt == null :
                    journal.Receipt != null && DecisionHash(receipt) == DecisionHash(journal.Receipt)) &&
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
                Require(old.Name == current.Name &&
                    old.EntryPoint == current.EntryPoint && old.OtherOwners == current.OtherOwners);
                if (!old.Exclusive)
                {
                    Require(Same(old.Current, current.Current));
                    continue;
                }

                var part = parts[j];
                Require(Same(old.Current, part.Original) && old.Current != null);
                var captured = work?.ObserveFile(part.Name, out _);
                if (part.State == RemovalStep.Deleting && current.Current == null && captured == null &&
                    progress.Phase is RemovalPhase.Deleting or RemovalPhase.Returning)
                {
                    // ENOENT after DeletePending is not a successful unlink.
                    returning = true;
                    parts[j++] = part;
                    continue;
                }
                part = ReconcilePart(part, progress.Phase, source, work, binding);
                if (part.State == RemovalStep.Captured) expected++;
                var remaining = part.State == RemovalStep.Removed ? null : part.Captured ?? (FileStamp?)part.Original;
                files[i] = old with { Current = remaining, State = remaining == null ? ArchiveFileState.Missing : old.State };
                parts[j++] = part;
            }
            Require((work?.EnumerateNames().Count() ?? 0) == expected &&
                (progress.Phase != RemovalPhase.Metadata || parts.All(p => p.State == RemovalStep.Removed)));
            progress = progress with { Workspace = location ?? progress.Workspace, Parts = parts.ToImmutable() };
            return (plan with { Block = returning ? ArchiveRemovalBlock.Uncertain : ArchiveRemovalBlock.None,
                CanReturn = returning, Operation = progress.Operation,
                Files = files.ToImmutable(), Removed = parts.Count(p => p.State == RemovalStep.Removed) },
                journal with { Progress = progress });

            bool Same(FileStamp? saved, FileStamp? actual) => saved == null ? actual == null :
                actual != null && new ArchiveFileEvidence(saved.Value, true).Matches(actual.Value, binding);
        }
    }
}
