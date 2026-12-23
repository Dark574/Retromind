using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.LocalArchive;

internal sealed partial class LocalArchiveStore
{
    internal Task<string?> ReturnTransferAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var volume = OpenVolume(false)!;
        using var archive = OpenMetadata(volume, true, allowTransfer: true)!;
        var journal = ReadTransfer(archive) ?? throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
        if (archive.Index.Products.GetValueOrDefault(journal.Product)?.Packages.Any(p => p.Id == journal.Package) == true)
            throw new LocalArchiveException(LocalArchiveFailure.AlreadyRegistered);
        var external = journal.Source.Kind == LocalTransferKind.External;
        var sourceAvailable = true;
        TransferJournal restored;
        try { restored = RestoreTransferBinding(volume, journal); }
        catch (Exception ex) when (external && ex is IOException or UnauthorizedAccessException)
        {
            restored = RestoreTransferBinding(volume, journal, localOnly: true);
            sourceAvailable = false;
        }
        var rebound = !ReferenceEquals(journal, restored);
        journal = restored;
        using var reservation = ReserveTransfer(journal);
        using var source = OpenSource();
        LocalTransferLease? OpenSource()
        {
            if (!sourceAvailable) return null;
            try { return OpenTransferSource(journal, false, ct); }
            catch (Exception ex) when (external && ex is IOException or UnauthorizedAccessException) { return null; }
        }
        if (!journal.Returning || rebound)
        {
            journal = journal with { Returning = true };
            SaveTransfer(archive, journal);
        }

        var stageName = ".retromind-local-transfer-" + journal.Operation.ToString("N");
        using var parent = OpenParent(volume.Root, journal.Target, out var targetName);
        if (parent.Identity != journal.TargetParent)
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, journal.Target);
        var published = journal.Stage != null && parent.ReadEntry(targetName, out _) == journal.Stage;
        var stageParent = published ? parent : volume.Root;
        var name = published ? targetName : stageName;
        var identity = stageParent.ReadEntry(name, out _);
        string? retainedPath = null;
        if (identity != null)
        {
            if (journal.Stage != null && journal.Stage != identity)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, name);
            using var stage = stageParent.OpenChildDirectory(name, identity.Value);
            if (journal.Stage == null && stage.EnumerateNames().Any())
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, name);
            ReturnMembers(stage, journal.Parts, "");
            if (external && stage.EnumerateNames().Any())
            {
                // Some original files can no longer be proved. Preserve every
                // remaining copy at a visible location, without registering an
                // incomplete installer or overwriting anything in either archive.
                if (!published)
                {
                    var destination = parent;
                    if (parent.ReadEntry(targetName, out _) != null)
                    {
                        destination = volume.Root;
                        var suggested = "Recovered-" + journal.Operation.ToString("N");
                        targetName = suggested;
                        for (var index = 2; destination.ReadEntry(targetName, out _) != null; index++)
                            targetName = suggested + " (" + index + ")";
                        journal = journal with { Target = targetName, TargetParent = destination.Identity };
                        SaveTransfer(archive, journal);
                    }
                    archive.Verify();
                    stage.Flush();
                    stageParent.PublishNewDirectory(name, stage.Identity, targetName, destination);
                    destination.Flush();
                    stageParent.Flush();
                }
                retainedPath = Path.Combine(volume.Path, journal.Target);
            }
            else
            {
                stageParent.RemoveEmptyChildDirectory(name, identity.Value);
                stageParent.Flush();
            }
        }
        else if (journal.Source.Kind != LocalTransferKind.External)
        {
            // A prior return may already have removed the private directory.
            foreach (var part in journal.Parts)
            {
                using var original = OpenParent(source!.Root, part.Source, out var file);
                if (original.Identity != part.Parent || original.ObserveFile(file) is not { } current ||
                    !ArchiveRemovalExecutor.SameAfterMove(part.Original, current))
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
            }
        }
        archive.Verify();
        if (journal.Source.Kind != LocalTransferKind.External)
            ArchiveTransferGuard.Clear(source!.Root, journal.Operation, source.Verify);
        ClearTransfer(archive, journal.Operation);
        return retainedPath;

        void ReturnMembers(DirectoryHandle stage, TransferPart[] parts, string prefix)
        {
            var groups = parts.GroupBy(part => part.Target[prefix.Length..].Split('/')[0])
                .ToDictionary(group => group.Key, StringComparer.Ordinal);
            foreach (var member in stage.EnumerateNames().ToArray())
            {
                ct.ThrowIfCancellationRequested();
                if (!external) source!.Verify();
                archive.Verify();
                if (!groups.TryGetValue(member, out var group))
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, member);
                if (group.All(part => part.Target != prefix + member))
                {
                    var childIdentity = stage.ReadEntry(member, out _) ?? throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
                    using var child = stage.OpenChildDirectory(member, childIdentity);
                    ReturnMembers(child, group.ToArray(), prefix + member + "/");
                    if (!child.EnumerateNames().Any()) stage.RemoveEmptyChildDirectory(member, childIdentity);
                    stage.Flush();
                    continue;
                }
                var part = group.Single();
                var stamp = stage.ObserveFile(member) ?? throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
                if (journal.Source.Kind == LocalTransferKind.External)
                {
                    if (part.Transferred != null ? stamp != part.Transferred :
                        part.Created != stamp.Identity && !(part.Created == null && stamp.Size == 0))
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, member);
                    if (!OriginalStillPresent(part)) continue;
                    if (stage.RemoveVerifiedFile(member, stamp) != VerifiedFileRemoval.Removed)
                        throw new LocalArchiveException(LocalArchiveFailure.CannotSave, member);
                }
                else
                {
                    if (part.Transferred != null ? stamp != part.Transferred : !ArchiveRemovalExecutor.SameAfterMove(part.Original, stamp))
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, member);
                    using var original = OpenParent(source!.Root, part.Source, out var originalName);
                    if (original.Identity != part.Parent || original.ReadEntry(originalName, out _) != null)
                        throw new LocalArchiveException(LocalArchiveFailure.TargetExists, part.Source);
                    using var pin = stage.PinFile(member, stamp);
                    stage.MoveEntryTo(member, original, originalName);
                    if (original.ObserveFile(originalName) is not { } restored ||
                        stage.ObservePinned(pin) != restored || !ArchiveRemovalExecutor.SameAfterMove(stamp, restored))
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, member);
                    original.Flush();
                }
                stage.Flush();
            }
            if (journal.Source.Kind != LocalTransferKind.External)
            {
                foreach (var part in parts)
                {
                    using var original = OpenParent(source!.Root, part.Source, out var file);
                    if (original.Identity != part.Parent || original.ObserveFile(file) is not { } current ||
                        !ArchiveRemovalExecutor.SameAfterMove(part.Original, current))
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                }
            }
        }

        bool OriginalStillPresent(TransferPart part)
        {
            if (source == null) return false;
            try
            {
                source.Verify();
                using var original = OpenParent(source.Root, part.Source, out var name);
                return original.Identity == part.Parent && original.ObserveFile(name) == part.Original;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }, ct);
}
