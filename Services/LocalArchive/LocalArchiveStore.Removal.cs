using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;
using static Retromind.Services.LocalArchive.LocalArchiveManifest;

namespace Retromind.Services.LocalArchive;

internal sealed record LocalArchiveRemovalResult(ArchiveRemovalBlock Block, LocalArchiveCatalog? Catalog);

internal sealed partial class LocalArchiveStore
{
    internal Task<ArchiveRemovalPlan> PrepareRemovalAsync(LocalArchiveCatalog catalog, LocalArchivePackageKey key,
        DownloadManagerService queue, CancellationToken ct = default) => Task.Run(() =>
    {
        var plan = InitialRemovalPlan(catalog, key);
        var use = queue.GetArchiveUse(plan.Key);
        if (use != ArchiveUse.None) return plan with { Block = InUse, Use = use };
        try
        {
            using var volume = OpenVolume(allowMissing: false)!;
            using var metadata = OpenMetadata(volume, write: false, exclusive: true, allowRemoval: true, observed: catalog) ??
                throw new LocalArchiveException(LocalArchiveFailure.Unavailable);
            using var session = new ArchiveManifestRemovalSession(volume.Root);
            var prepared = InspectRemoval(volume, metadata, session, plan, key, queue);
            metadata.Verify();
            ct.ThrowIfCancellationRequested();
            return prepared.Plan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var pending = catalog.Manifest.Removal;
            return pending?.Selection.Key.Package == plan.Key.Package && ex is InvalidDataException
                ? plan with { Block = Uncertain, Operation = pending.Progress.Operation }
                : plan with { Block = RemovalFailure(ex) };
        }
    }, ct);

    internal Task<LocalArchiveRemovalResult> RemoveAsync(LocalArchiveCatalog catalog, LocalArchivePackageKey key,
        ArchiveRemovalPlan confirmed, DownloadManagerService queue, Func<bool> current,
        Action<RemovalEvent, string>? checkpoint = null) => Task.Run(() =>
    {
        if ((!confirmed.CanPlan && !confirmed.CanReturn) || !current()) return new LocalArchiveRemovalResult(StaleMetadata, null);
        using var reservation = queue.ReserveRemovalPlan(confirmed);
        if (reservation == null) return new LocalArchiveRemovalResult(InUse, null);
        try
        {
            using var volume = OpenVolume(allowMissing: false)!;
            using var metadata = OpenMetadata(volume, write: true, allowRemoval: true, observed: catalog) ??
                throw new LocalArchiveException(LocalArchiveFailure.Unavailable);
            using var session = new ArchiveManifestRemovalSession(volume.Root);
            var (plan, journal) = InspectRemoval(volume, metadata, session, InitialRemovalPlan(catalog, key), key, queue);
            if (!plan.CanPlan && !plan.CanReturn) return new LocalArchiveRemovalResult(plan.Block, metadata.Catalog);
            if (!plan.SamePreview(confirmed) || !current()) return new LocalArchiveRemovalResult(StaleMetadata, metadata.Catalog);
            // Older development clients must reject the manifest before a
            // separate journal can authorize any physical change.
            metadata.ClearCompletedRemoval();
            if (metadata.Manifest.Version != CurrentVersion && metadata.Manifest.Removal == null && plan.Files.Any(file => file.Exclusive))
                metadata.Save(metadata.Manifest, BeforePublish);
            plan = plan with { Snapshot = plan.Snapshot! with { Manifest = metadata.Stamp, Receipt = metadata.Stamp,
                Authority = metadata.JournalStamp } };
            var (product, package) = Find(metadata, key);
            var members = Members(package).ToHashSet(StringComparer.Ordinal);
            var remaining = product.Packages.Where(part => part.Id != package.Id).ToArray();
            var updated = metadata.Manifest with
            {
                Version = CurrentVersion, Removal = null,
                Products = metadata.Manifest.Products.Where(row => row.Id != product.Id || remaining.Length != 0)
                    .Select(row => row.Id == product.Id ? row with { Packages = remaining } : row).ToArray(),
                Files = metadata.Manifest.Files.Where(file => !members.Contains(file.Path) || metadata.Index.Consumers[file.Path] > 1).ToArray()
            };
            var index = updated.Index();
            session.Execute(plan, journal, progress =>
            {
                var first = metadata.Manifest.Removal == null;
                metadata.SaveRemoval(progress, BeforePublish);
                if (first) checkpoint?.Invoke(RemovalEvent.JournalPublished, progress.Progress.Folder);
            }, returning =>
            {
                var result = returning ? metadata.Manifest with { Version = CurrentVersion, Removal = null } : updated;
                result = result with { CompletedRemoval = metadata.Manifest.Removal?.Progress.Operation ?? result.CompletedRemoval };
                metadata.Save(result, BeforePublish, returning ? metadata.Index : index);
                checkpoint?.Invoke(RemovalEvent.ManifestCommitted, ManifestName);
                metadata.ClearCompletedRemoval();
            }, Verify, checkpoint ?? ((_, _) => { }));
            return new LocalArchiveRemovalResult(plan.CanReturn ? Uncertain : None, metadata.Catalog);

            void Verify()
            {
                metadata.Verify();
                Require(current() && queue.GetRemovalUse(plan) == ArchiveUse.None);
            }

            void BeforePublish()
            {
                _beforeManifestPublish?.Invoke();
                Verify();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { return new LocalArchiveRemovalResult(RemovalFailure(ex), null); }
    });

    private ArchiveRemovalPlan InitialRemovalPlan(LocalArchiveCatalog catalog, LocalArchivePackageKey key)
    {
        var product = catalog.Index.Products.GetValueOrDefault(key.Product);
        var package = product?.Packages.FirstOrDefault(part => part.Id == key.Package);
        return new(new(DownloadStore.Local, key.Archive.ToString("N"), key.Product.ToString("N"), key.Package.ToString("N")),
            ArchiveFolder, ".", product?.Title ?? "", package?.Version, package?.Platform.ToString().ToLowerInvariant() ?? "",
            package?.Language, "", UnknownPackage, ArchiveUse.None, [], null) { PackageType = package?.Type.ToString() };
    }

    private static (ArchiveRemovalPlan Plan, ArchiveManifestRemoval? Journal) InspectRemoval(Volume volume, Metadata metadata,
        ArchiveManifestRemovalSession session, ArchiveRemovalPlan plan, LocalArchivePackageKey key, DownloadManagerService queue)
    {
        var (product, package) = Find(metadata, key);
        var revision = Revision(package, metadata.Index);
        plan = plan with { Key = plan.Key with { Revision = revision }, Revision = revision,
            Registration = StoreInstallationReceipt.Hash(System.Text.Json.JsonSerializer.Serialize(new { product.Title, package }, Json)),
            Snapshot = session.Snapshot(metadata.Stamp, metadata.Stamp) with { Authority = metadata.JournalStamp }, Metadata = ArchiveMetadataWork.RetirePackage };
        var members = package.Companions.Append(package.Entry).ToArray();
        if (metadata.Manifest.Removal is { } journal)
        {
            if (journal.Selection.Key != plan.Key) return (plan with { Block = PendingRemoval }, null);
            var resumed = session.Resume(plan, journal, metadata.Index.References, members);
            var use = queue.GetRemovalUse(resumed.Plan);
            return (use == ArchiveUse.None ? resumed.Plan : resumed.Plan with { Block = InUse, Use = use, CanReturn = false }, resumed.Journal);
        }
        var files = ImmutableArray.CreateBuilder<ArchiveRemovalFile>();
        var medium = volume.Root.ReadExtFileSystemBinding();
        foreach (var member in members)
        {
            var file = metadata.Index.Files[member];
            // V1 recorded a digest of file metadata. It describes the earlier
            // observation in the dialog and requires no payload access.
            files.Add(session.Observe(member, file.RecordedStamp is { } stamp ? new(stamp, true) : null, file.ParentIdentity,
                actual => file.Observation != null && actual.Size == file.Bytes &&
                    file.Observation == FileObservation(medium, actual),
                metadata.Index.References, plan.Key.Package, member == package.Entry));
        }
        plan = plan with { Files = files.ToImmutable(), Block = ArchiveManifestRemovalSession.BlockFor(files.ToImmutable()) };
        var usage = queue.GetRemovalUse(plan);
        return (usage == ArchiveUse.None ? plan : plan with { Block = InUse, Use = usage }, null);
    }

    private static ArchiveRemovalBlock RemovalFailure(Exception ex) => ex switch
    {
        LocalArchiveException { Failure: LocalArchiveFailure.Busy } => ArchiveBusy,
        LocalArchiveException { Failure: LocalArchiveFailure.Unavailable } => VolumeUnavailable,
        LocalArchiveException { Failure: LocalArchiveFailure.DifferentArchive or LocalArchiveFailure.ProviderOverlap } => VolumeMismatch,
        LocalArchiveException { Failure: LocalArchiveFailure.UnknownProduct or LocalArchiveFailure.DifferentPackage } => UnknownPackage,
        LocalArchiveException { Failure: LocalArchiveFailure.ChangedFile } or InvalidDataException => StaleMetadata,
        ArchiveRemovalUnsupportedFileSystem or LocalArchiveException { Failure: LocalArchiveFailure.UnsupportedFileSystem } => UnsupportedFileSystem,
        DirectoryNotFoundException => DirectoryUnavailable,
        UnauthorizedAccessException => AccessDenied,
        IOException error when Retromind.Helpers.LinuxFileSystemHelper.IsUnsafeEntry(error) => UnsafePath,
        _ => StorageFailure
    };
}
