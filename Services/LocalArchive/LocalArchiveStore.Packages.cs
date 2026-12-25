using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.LocalInstall;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.LocalArchive.LocalArchiveManifest;

namespace Retromind.Services.LocalArchive;

internal enum LocalArchiveFileState { Pending, Missing, Unavailable, Stale, Changed, Confirmed }
internal sealed record LocalArchiveCatalog(LocalArchiveManifest Manifest, LocalArchiveIndex Index, FileStamp? Stamp = null,
    FileStamp? JournalStamp = null);
internal sealed record LocalArchivePackageKey(Guid Archive, Guid Product, Guid Package);
internal sealed record LocalArchivePackageRef(LocalArchivePackageKey Key, string Revision);
internal sealed record LocalArchivePackageEdit(LocalArchivePackageKey Key, LocalArchiveProduct OriginalProduct,
    LocalArchivePackage Original, Guid? Destination, string Title, string Name, LocalArchivePackageType Type,
    string? Version, string? Language)
{
    internal LocalArchiveGameLink? GameLink { get; init; } = Original.GameLink;
    internal string? OriginHint { get; init; } = Original.OriginHint;
    internal LocalArchiveSelectionFile[]? CompanionSelection { get; init; }
    internal bool ConfirmedParts { get; init; }
    internal LocalArchiveMainChoice? MainChoice { get; init; }
    internal Func<LocalArchivePackageKey, bool>? LibraryReference { get; init; }
    internal Func<LocalArchivePackageKey, IDisposable?>? ReserveAssignment { get; init; }
}
internal sealed record LocalArchiveEditResult(LocalArchiveCatalog Catalog, Guid Product);
internal sealed record LocalArchiveStock(IReadOnlyDictionary<string, LocalArchiveFileState> Files);
internal sealed record LocalArchiveVerification(LocalArchiveCatalog Catalog, LocalArchiveStock Stock, int Opened, long Bytes);

internal sealed partial class LocalArchiveStore
{
    internal Task<LocalArchiveCatalog?> CatalogAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: true);
        using var metadata = volume == null ? null : OpenMetadata(volume, write: false, allowRemoval: true);
        return metadata?.Catalog;
    }, ct);

    internal Task<LocalArchiveStock> CheckStockAsync(LocalArchiveCatalog catalog, LocalArchivePackage? package = null,
        CancellationToken ct = default) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        VerifyCatalog(volume, catalog.Manifest.Archive);
        var medium = volume.Root.ReadExtFileSystemBinding();
        var paths = package == null ? catalog.Index.Files.Keys : Members(package);
        var results = new Dictionary<string, LocalArchiveFileState>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var file = catalog.Index.Files[path];
            try
            {
                var stamp = Observe(volume, path).Stamp;
                results[path] = stamp.Size != file.Bytes || file.Damaged ? LocalArchiveFileState.Changed
                    : file.Observation == null ? LocalArchiveFileState.Stale
                    : file.Observation == FileObservation(medium, stamp) ? LocalArchiveFileState.Confirmed
                    : medium == null ? LocalArchiveFileState.Stale : LocalArchiveFileState.Changed;
            }
            catch (LocalArchiveException ex) when (ex.Failure == LocalArchiveFailure.MissingFile)
            {
                results[path] = LocalArchiveFileState.Missing;
            }
            catch (LocalArchiveException ex) when (ex.Failure == LocalArchiveFailure.UnsafeFile)
            {
                results[path] = LocalArchiveFileState.Unavailable;
            }
        }
        VerifyCatalog(volume, catalog.Manifest.Archive);
        return new LocalArchiveStock(results);
    }, ct);

    internal Task<LocalArchiveEditResult> EditAsync(LocalArchivePackageEdit edit,
        Func<LocalArchivePackageKey, bool> packageInUse, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (!IsLabel(edit.Title, 256) || !IsLabel(edit.Name, 256) || !Enum.IsDefined(edit.Type) ||
            !OptionalLabel(edit.Version, 256) || !OptionalLabel(edit.Language, 64) || !OptionalLabel(edit.OriginHint, 256) ||
            edit.GameLink is { IsValid: false } && edit.GameLink != edit.Original.GameLink)
            throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
        using var volume = OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: true)!;
        var (product, package) = Find(metadata, edit.Key);
        if (product.Title != edit.OriginalProduct.Title || !SameMetadata(package, edit.Original))
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
        var target = edit.Destination;
        var title = edit.Title;
        if (edit.MainChoice is { } choice)
        {
            var resolved = LocalArchiveMainChoice.Resolve(metadata.Manifest, edit.GameLink,
                choice.PreferredGroup, choice.NewGroup, product, package.Id);
            if (edit.Type != LocalArchivePackageType.MainGame || resolved.Conflict || resolved != choice.Preview)
                throw new LocalArchiveException(LocalArchiveFailure.AssignmentChanged);
            target = resolved.Group;
        }
        // The initial import and subsequent assignment use the same explicit local product identity.
        if (edit.Type != LocalArchivePackageType.MainGame && edit.GameLink?.Key.Kind == LocalArchiveGameKind.Local &&
            edit.GameLink.Key.Archive == metadata.Manifest.Archive && Guid.TryParseExact(edit.GameLink.Key.Id, "N", out var linked) &&
            metadata.Index.Products.GetValueOrDefault(linked) is { } group && group.Packages.Any(p => p.Type == LocalArchivePackageType.MainGame))
        {
            target = group.Id;
            title = group.Title;
        }
        else if (edit.Type != LocalArchivePackageType.MainGame && package.GameLink?.Key.Kind == LocalArchiveGameKind.Local &&
            product.Packages.Length > 1 && edit.GameLink != package.GameLink && target == product.Id)
        {
            target = null;
            title = edit.GameLink?.TitleHint ?? edit.Name;
        }
        var destination = target is { } id
            ? metadata.Index.Products.GetValueOrDefault(id) ?? throw new LocalArchiveException(LocalArchiveFailure.UnknownProduct)
            : new LocalArchiveProduct(Guid.NewGuid(), title, []);
        var updated = package with { Name = edit.Name, Type = edit.Type, Version = edit.Version, Language = edit.Language };
        var moving = destination.Id != product.Id;
        var changesMainReference = moving || package.Type == LocalArchivePackageType.MainGame && updated.Type != package.Type;
        var changesRegistration = moving || updated != package;
        updated = updated with { GameLink = edit.GameLink, OriginHint = edit.OriginHint };
        var changesMetadata = changesRegistration || updated != package || title != product.Title;
        var assignmentChanged = changesMainReference || edit.MainChoice != null && changesMetadata;
        if (changesMainReference && !LocalArchiveMainChoice.CanLeaveGroup(metadata.Manifest, product, package.Id))
            throw new LocalArchiveException(LocalArchiveFailure.AssignmentReferenced);
        if ((changesRegistration || assignmentChanged) && packageInUse(edit.Key))
            throw new LocalArchiveException(LocalArchiveFailure.ActiveInstallation);
        if (changesMainReference && edit.LibraryReference?.Invoke(edit.Key) == true)
            throw new LocalArchiveException(LocalArchiveFailure.AssignmentReferenced);
        using var reservation = assignmentChanged ? edit.ReserveAssignment?.Invoke(edit.Key) : null;
        if (assignmentChanged && edit.ReserveAssignment != null && reservation == null)
            throw new LocalArchiveException(LocalArchiveFailure.ActiveInstallation);
        var files = metadata.Manifest.Files;
        LocalArchiveSelectionFile[]? verified = null;
        if (edit.CompanionSelection is { } parts && !parts.Select(part => part.Path).Order(StringComparer.Ordinal).SequenceEqual(package.Companions.Order(StringComparer.Ordinal)))
        {
            if (packageInUse(edit.Key)) throw new LocalArchiveException(LocalArchiveFailure.ActiveInstallation);
            var entry = Observe(volume, package.Entry);
            var chosen = parts.Select(part =>
            {
                var observed = Observe(volume, part.Path);
                if (!package.Companions.Contains(part.Path, StringComparer.Ordinal) &&
                    (part != observed || metadata.Index.Entries.ContainsKey(part.Path)))
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Path);
                return observed;
            }).ToArray();
            var request = new LocalArchiveImport(new(entry, package.Platform, [], false, ZipEntry: package.ZipEntry), chosen, product.Id, title,
                updated.Type, updated.Name, updated.Version, updated.Language, edit.ConfirmedParts);
            ValidateImport(request);
            if (package.ZipEntry != null)
                ValidateZip(request, Path.Combine(volume.Path, package.Entry), ct, validateContent: false,
                    previousCompanions: ZipCompanionPaths(package.Entry, package.Companions));
            var detected = package.ZipEntry != null ? (Array.Empty<LocalArchivePartCandidate>(), false) : FindCompanions(volume, entry, package.Platform, ct);
            verified = chosen.Prepend(entry).ToArray();
            var members = verified.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
            ValidateParts(request, detected, members);
            var numbered = package.Companions.Concat(detected.Item1.Where(part => part.Suggested).Select(part => part.File.Path))
                .Where(path => Path.GetDirectoryName(path) == Path.GetDirectoryName(package.Entry) &&
                    InstallerPartNames.PartNumber(Path.GetFileName(package.Entry), Path.GetFileName(path)) != null);
            if (numbered.FirstOrDefault(path => !members.Contains(path)) is { } missing)
                throw new LocalArchiveException(LocalArchiveFailure.MissingPart, missing);
            var (added, refreshed, _, _) = await RecordMembersAsync(volume, metadata.Index, verified, null, ct).ConfigureAwait(false);
            files = [.. files.Where(file => !package.Companions.Contains(file.Path, StringComparer.Ordinal) || members.Contains(file.Path) ||
                metadata.Index.Consumers[file.Path] > 1).Select(file => refreshed.GetValueOrDefault(file.Path, file)), .. added];
            updated = updated with { Companions = chosen.Select(part => part.Path).Order(StringComparer.Ordinal).ToArray() };
        }
        if (!changesMetadata && verified == null)
            return new LocalArchiveEditResult(metadata.Catalog, product.Id);

        var products = metadata.Manifest.Products.Select(current =>
        {
            if (current.Id == product.Id)
                return current with
                {
                    Title = destination.Id == product.Id ? title : current.Title,
                    Packages = destination.Id == product.Id
                        ? current.Packages.Select(part => part.Id == package.Id ? updated : part).ToArray()
                        : current.Packages.Where(part => part.Id != package.Id).ToArray()
                };
            return current.Id == destination.Id ? current with { Packages = [..current.Packages, updated] } : current;
        }).ToArray();
        if (moving && product.Packages.Length == 1)
            products = products.Where(current => current.Id != product.Id).ToArray();
        if (target == null)
        {
            if (products.Length >= MaxProducts)
                throw new LocalArchiveException(LocalArchiveFailure.ArchiveTooLarge);
            products = [..products, destination with { Packages = [updated] }];
        }
        var result = metadata.Manifest with { Products = products, Files = files };
        var index = result.Index();
        metadata.Save(result, () =>
        {
            ct.ThrowIfCancellationRequested();
            _beforeManifestPublish?.Invoke();
            if ((changesRegistration || assignmentChanged || verified != null) && packageInUse(edit.Key))
                throw new LocalArchiveException(LocalArchiveFailure.ActiveInstallation);
            if (changesMainReference && edit.LibraryReference?.Invoke(edit.Key) == true)
                throw new LocalArchiveException(LocalArchiveFailure.AssignmentReferenced);
            if (verified != null) VerifyFiles(volume, verified, ct);
        }, index);
        return new LocalArchiveEditResult(metadata.Catalog, destination.Id);
    }, ct);

    internal Task<LocalArchiveVerification> VerifyAsync(LocalArchivePackageKey key, IProgress<LocalArchiveProgress>? progress,
        CancellationToken ct) => Task.Run(async () =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: true)!;
        var (_, package) = Find(metadata, key);
        var updates = new Dictionary<string, LocalArchiveFile>(StringComparer.Ordinal);
        var results = new Dictionary<string, LocalArchiveFileState>(StringComparer.Ordinal);
        var inspected = new List<LocalArchiveSelectionFile>();
        var paths = Members(package).ToArray();
        var medium = volume.Root.ReadExtFileSystemBinding();
        var total = SumBytes(paths, metadata.Index);
        long bytes = 0;
        var opened = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                var reference = metadata.Index.Files[path];
                LocalArchiveSelectionFile observed;
                try { observed = Observe(volume, path); }
                catch (LocalArchiveException ex) when (ex.Failure is LocalArchiveFailure.MissingFile or LocalArchiveFailure.UnsafeFile)
                {
                    results[path] = ex.Failure == LocalArchiveFailure.MissingFile ? LocalArchiveFileState.Missing : LocalArchiveFileState.Unavailable;
                    continue;
                }
                inspected.Add(observed);
                progress?.Report(new(bytes, total, path));
                var hash = await HashAsync(volume, observed, buffer, bytes, total, progress, ct).ConfigureAwait(false);
                opened++;
                bytes = Retromind.Services.Stores.StoreDiskSpaceHelper.SaturatingAdd(bytes, observed.Stamp.Size);
                var matched = hash == reference.Sha256 && observed.Stamp.Size == reference.Bytes;
                results[path] = matched ? LocalArchiveFileState.Confirmed : LocalArchiveFileState.Changed;
                updates[path] = reference with
                {
                    Observation = matched ? FileObservation(medium, observed.Stamp) : null,
                    CheckedAt = DateTimeOffset.UtcNow,
                    Damaged = !matched,
                    RecordedStamp = matched ? observed.Stamp : reference.RecordedStamp,
                    ParentIdentity = matched ? observed.Parent : reference.ParentIdentity
                };
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        var result = metadata.Manifest with { Files = metadata.Manifest.Files.Select(file => updates.GetValueOrDefault(file.Path, file)).ToArray() };
        var index = result.Index();
        metadata.Save(result, () => VerifyFiles(volume, [..inspected], ct), index);
        return new LocalArchiveVerification(metadata.Catalog, new(results), opened, bytes);
    }, ct);

    internal Task<T> PrepareInstallAsync<T>(LocalArchivePackageKey key, Func<LocalArchiveInstallSource, T> use,
        CancellationToken ct, bool additional = false) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: false) ?? throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        var (product, package) = Find(metadata, key);
        var selected = ReadMembers(volume, metadata.Index, package, ct, additional);
        var source = InspectEntry(volume, package, selected[0]);
        var reference = new LocalArchivePackageRef(key, Revision(package, metadata.Index));
        return use(new(reference, product.Title, package.Version, SumBytes(Members(package), metadata.Index), source, package.Name, package.GameLink));
    }, ct);

    internal Task<LocalArchivePackageKey> FindAdditionalEntryAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: false) ?? throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        var relative = RelativePath(volume, path);
        if (!metadata.Index.Entries.TryGetValue(relative, out var package) || package.Type == LocalArchivePackageType.MainGame)
            throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, path);
        var product = metadata.Manifest.Products.Single(product => product.Packages.Contains(package));
        return new LocalArchivePackageKey(metadata.Manifest.Archive, product.Id, package.Id);
    }, ct);

    internal Task<bool> EnrollAsync(LocalArchiveInstallSource source, Func<bool> enqueue, CancellationToken ct,
        IReadOnlyList<LocalArchiveFamilyStep>? family = null) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: false) ?? throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        var (product, package) = Find(metadata, source.Package.Key);
        ct.ThrowIfCancellationRequested();
        if (family != null)
            foreach (var step in family)
            {
                var (group, additional) = Find(metadata, step.Source.Key);
                if (!IsFamilyMember(metadata.Manifest.Archive, product, package, group, additional) ||
                    additional.Name != step.Name || additional.Version != step.Version || additional.Language != step.Language ||
                    Revision(additional, metadata.Index) != step.Source.Revision) return false;
            }
        return source.Title == product.Title && source.Version == package.Version &&
            source.Package.Revision == Revision(package, metadata.Index) && enqueue();
    }, ct);

    internal Task<LocalArchiveFamilyStep[]> PrepareFamilyAsync(LocalArchivePackageKey key, CancellationToken ct) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: false) ?? throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        var (product, main) = Find(metadata, key);
        var steps = new List<LocalArchiveFamilyStep>();
        foreach (var group in metadata.Manifest.Products)
            foreach (var package in group.Packages.Where(package => IsFamilyMember(metadata.Manifest.Archive, product, main, group, package)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (Members(package).Any(path => metadata.Index.Files[path].Damaged)) continue;
                    _ = ReadMembers(volume, metadata.Index, package, ct, additional: true);
                    steps.Add(new(new(new(metadata.Manifest.Archive, group.Id, package.Id), Revision(package, metadata.Index)),
                        package.Name, package.Version, package.Language));
                }
                catch (LocalArchiveException ex) when (ex.Failure is LocalArchiveFailure.MissingFile or LocalArchiveFailure.UnsafeFile or LocalArchiveFailure.ChangedFile) { }
            }
        return steps.ToArray();
    }, ct);

    private static bool IsFamilyMember(Guid archive, LocalArchiveProduct product, LocalArchivePackage main,
        LocalArchiveProduct group, LocalArchivePackage addon) => main.Type == LocalArchivePackageType.MainGame &&
        addon.Type is LocalArchivePackageType.Expansion or LocalArchivePackageType.Patch && addon.Platform == main.Platform &&
        (addon.Language == null || main.Language == null || string.Equals(addon.Language, main.Language, StringComparison.OrdinalIgnoreCase)) &&
        (addon.GameLink is { Key.Kind: LocalArchiveGameKind.Local } link
            ? link.Key.Archive == archive && link.Key.Id == product.Id.ToString("N") : addon.GameLink == null && group.Id == product.Id);

    internal Task<VerifiedSource> OpenInstallerAsync(LocalArchivePackageRef reference, IProgress<LocalArchiveProgress>? progress,
        CancellationToken ct, bool additional = false, Guid? operation = null) => Task.Run(async () =>
    {
        var volume = OpenVolume(allowMissing: false)!;
        Metadata? metadata = null;
        LocalArchiveZipWork? zipWork = null;
        try
        {
            metadata = OpenMetadata(volume, write: false) ?? throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
            var (_, package) = Find(metadata, reference.Key);
            if (Revision(package, metadata.Index) != reference.Revision)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentPackage);
            var files = ReadMembers(volume, metadata.Index, package, ct, additional);
            var source = InspectEntry(volume, package, files[0]);
            var medium = volume.Root.ReadExtFileSystemBinding();
            var total = SumBytes(Members(package), metadata.Index);
            long bytes = 0;
            var opens = 0;
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var saved = metadata.Index.Files[file.Path];
                    var observation = FileObservation(medium, file.Stamp);
                    if (saved.Damaged || observation == null || saved.Observation != observation)
                    {
                        var hash = await HashAsync(volume, file, buffer, bytes, total, progress, ct).ConfigureAwait(false);
                        if (hash != saved.Sha256)
                            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);
                        opens++;
                    }
                    bytes = Retromind.Services.Stores.StoreDiskSpaceHelper.SaturatingAdd(bytes, file.Stamp.Size);
                    progress?.Report(new(bytes, total, file.Path));
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            VerifyFiles(volume, files, ct);
            metadata.Verify();
            if (package.ZipEntry != null)
            {
                var companions = ZipCompanionPaths(package.Entry, files.Skip(1).Select(part => part.Path));
                zipWork = LocalArchiveZipWork.Extract(_profile, operation ?? Guid.NewGuid(), source, package.ZipEntry, ct,
                    files.Skip(1).Zip(companions, (file, relative) => (Path.Combine(volume.Path, file.Path), relative, file.Stamp)).ToArray());
                source = zipWork.Source;
            }
            var keep = metadata;
            var result = new VerifiedSource(source, volume.Path, total, opens, files.Select(file => file.Path).ToArray(), () =>
            {
                keep.Verify();
                VerifyFiles(volume, files, CancellationToken.None);
            }, () =>
            {
                zipWork?.Dispose();
                keep.Dispose();
                volume.Dispose();
            }, zipWork != null);
            metadata = null;
            return result;
        }
        catch
        {
            zipWork?.Dispose();
            metadata?.Dispose();
            volume.Dispose();
            throw;
        }
    }, ct);

    internal Task<string> PackageFolderAsync(LocalArchivePackageKey key, CancellationToken ct) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: false) ?? throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        var (_, package) = Find(metadata, key);
        using var parent = OpenParent(volume, package.Entry, out _);
        volume.Verify();
        return Path.GetDirectoryName(Path.Combine(volume.Path, package.Entry))!;
    }, ct);

    internal Task CheckConnectionAsync(Guid archive) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        VerifyCatalog(volume, archive);
    });

    private static void VerifyCatalog(Volume volume, Guid expected)
    {
        VerifyMarker(volume);
        if (volume.Root.ReadEntry(MetadataDirectory, out _) is not { } entry)
            throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        using var metadata = volume.Root.OpenChildDirectory(MetadataDirectory, entry);
        if (ReadIdentity(metadata, MarkerName) != expected)
            throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        volume.Verify();
    }

    private static (LocalArchiveProduct Product, LocalArchivePackage Package) Find(Metadata metadata, LocalArchivePackageKey key)
    {
        if (metadata.Manifest.Archive != key.Archive)
            throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        if (!metadata.Index.Products.TryGetValue(key.Product, out var product))
            throw new LocalArchiveException(LocalArchiveFailure.UnknownProduct);
        return (product, product.Packages.FirstOrDefault(package => package.Id == key.Package) ??
            throw new LocalArchiveException(LocalArchiveFailure.DifferentPackage));
    }

    internal static IEnumerable<string> Members(LocalArchivePackage package) => package.Companions.Prepend(package.Entry);

    internal static long SumBytes(IEnumerable<string> paths, LocalArchiveIndex index) =>
        paths.Aggregate(0L, (total, path) => Retromind.Services.Stores.StoreDiskSpaceHelper.SaturatingAdd(total, index.Files[path].Bytes));

    private static LocalArchiveSelectionFile[] ReadMembers(Volume volume, LocalArchiveIndex index, LocalArchivePackage package, CancellationToken ct, bool additional)
    {
        if ((package.Type != LocalArchivePackageType.MainGame) != additional)
            throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller);
        return Members(package).Select(path =>
        {
            ct.ThrowIfCancellationRequested();
            var selected = Observe(volume, path);
            if (selected.Stamp.Size != index.Files[path].Bytes)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
            return selected;
        }).ToArray();
    }

    private static LocalInstallerSource InspectEntry(Volume volume, LocalArchivePackage package, LocalArchiveSelectionFile selected) =>
        package.ZipEntry != null ? LocalArchiveZip.Describe(Path.Combine(volume.Path, selected.Path), selected.Stamp, package.Platform) :
        LocalInstallerSource.Inspect(Path.Combine(volume.Path, selected.Path)) is { } source &&
        source.Platform == package.Platform && source.Stamp == selected.Stamp
            ? source : throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, selected.Path);

    private static bool SameMetadata(LocalArchivePackage first, LocalArchivePackage second) =>
        first with { Companions = second.Companions } == second &&
        first.Companions.SequenceEqual(second.Companions, StringComparer.Ordinal);

    private static string Revision(LocalArchivePackage package, LocalArchiveIndex index) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            package.Id, package.Platform, package.Type, package.Entry,
            Files = Members(package).Select(path => new { Path = path, index.Files[path].Sha256, index.Files[path].Bytes }).ToArray(),
            package.ZipEntry
        }, RevisionJson)));

    private static readonly JsonSerializerOptions RevisionJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal sealed class VerifiedSource(LocalInstallerSource source, string root, long bytes, int opened, string[] paths, Action verify, Action dispose, bool extracted = false)
        : LocalInstallerLease
    {
        internal LocalInstallerSource Source { get; } = source;
        internal long Bytes { get; } = bytes;
        internal int Opened { get; } = opened;
        internal string[] Paths { get; } = paths;
        internal bool IsExtracted { get; } = extracted;
        internal override string Root => root;
        internal override void Verify() => verify();
        public override void Dispose() => dispose();
    }
}

internal sealed record LocalArchiveInstallSource(LocalArchivePackageRef Package, string Title, string? Version, long Bytes, LocalInstallerSource Source, string Name, LocalArchiveGameLink? GameLink = null);
