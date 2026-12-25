using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.LocalInstall;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.LocalArchive.LocalArchiveManifest;

namespace Retromind.Services.LocalArchive;

internal sealed record LocalArchiveSelectionFile(string Path, FileStamp Stamp, EntryIdentity? Parent = null);
internal sealed record LocalArchivePartCandidate(LocalArchiveSelectionFile File, bool Suggested);
internal sealed record LocalArchiveSelection(LocalArchiveSelectionFile Entry, LocalInstallPlatform Platform,
    LocalArchivePartCandidate[] Candidates, bool LargeFolder, LocalTransferSource? Transfer = null,
    LocalArchiveZipEntry[]? ZipEntries = null, string? ZipEntry = null);
internal sealed record LocalArchiveImport(LocalArchiveSelection Selection, LocalArchiveSelectionFile[] Companions,
    Guid? Product, string? Title, LocalArchivePackageType Type, string Name, string? Version, string? Language,
    bool ConfirmedParts, LocalArchiveGameLink? GameLink = null, string? OriginHint = null, string? TargetFolder = null)
{
    internal LocalArchiveMainChoice? MainChoice { get; init; }
}
internal sealed record LocalArchiveProgress(long Processed, long Total, string File);
internal sealed record LocalArchiveImportResult(Guid Product, Guid Package, int FilesHashed, long BytesHashed, string[]? MovedGogPaths = null);

internal sealed partial class LocalArchiveStore
{
    internal Task<LocalArchiveSelection> InspectAsync(string selected, CancellationToken ct = default) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: false)!;
        VerifyMarker(volume);
        var relative = RelativePath(volume, selected);
        var picked = Observe(volume, relative);
        if (LocalArchiveZip.IsZip(relative))
        {
            var entries = LocalArchiveZip.Inspect(Path.Combine(volume.Path, relative), picked.Stamp, ct);
            VerifyMarker(volume);
            return new LocalArchiveSelection(picked, entries[0].Platform, [], false, ZipEntries: entries,
                ZipEntry: entries.Length == 1 ? entries[0].Path : null);
        }
        var entry = LocalInstallerSource.Inspect(Path.Combine(volume.Path, relative));
        if (entry == null)
            throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, relative);
        if (entry.Stamp != picked.Stamp)
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, relative);

        var parts = FindCompanions(volume, picked, entry.Platform, ct);
        VerifyMarker(volume);
        return new LocalArchiveSelection(picked, entry.Platform, parts.Candidates, parts.LargeFolder);
    }, ct);

    internal Task<LocalArchiveSelectionFile[]> InspectCompanionsAsync(IEnumerable<string> paths, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            using var volume = OpenVolume(allowMissing: false)!;
            VerifyMarker(volume);
            return paths.Take(MaxPackageFiles).Select(path =>
            {
                ct.ThrowIfCancellationRequested();
                return Observe(volume, RelativePath(volume, path));
            }).ToArray();
        }, ct);

    internal Task<LocalArchiveImportResult> ImportAsync(LocalArchiveImport request, IProgress<LocalArchiveProgress>? progress = null,
        CancellationToken ct = default, bool groupAdditional = false) => Task.Run(() => request.Selection.Transfer == null
            ? ImportCoreAsync(request, progress, ct, groupAdditional) : TransferAsync(request, progress, ct, groupAdditional), ct);

    private async Task<LocalArchiveImportResult> ImportCoreAsync(LocalArchiveImport request,
        IProgress<LocalArchiveProgress>? progress, CancellationToken ct, bool groupAdditional)
    {
        ValidateImport(request);
        var entry = request.Selection.Entry;
        var selected = request.Companions.Prepend(entry).ToArray();
        var paths = selected.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);

        using var volume = OpenVolume(allowMissing: false)!;
        VerifyMarker(volume);
        VerifyFiles(volume, selected, ct);
        if (request.Selection.ZipEntry != null)
            ValidateZip(request, Path.Combine(volume.Path, entry.Path), ct);
        var detected = request.Selection.ZipEntry != null ? (Array.Empty<LocalArchivePartCandidate>(), false) : FindCompanions(volume, entry, request.Selection.Platform, ct);
        ValidateParts(request, detected, paths);
        using var archive = OpenMetadata(volume, write: true)!;
        request = ResolveImportGroup(archive, request, groupAdditional);
        return await RegisterAsync(volume, archive, request, progress, ct).ConfigureAwait(false);
    }

    private static LocalArchiveImport ResolveImportGroup(Metadata archive, LocalArchiveImport request, bool groupAdditional)
    {
        if (request.MainChoice is not { } choice)
            return groupAdditional ? ResolveAdditionalGroup(archive, request) : request;
        var target = LocalArchiveMainChoice.Resolve(archive.Manifest, request.GameLink, choice.PreferredGroup, choice.NewGroup);
        if (request.Type != LocalArchivePackageType.MainGame || target.Conflict ||
            target != (choice.Preview with { Archive = choice.Preview.Archive == Guid.Empty ? archive.Manifest.Archive : choice.Preview.Archive }))
            throw new LocalArchiveException(LocalArchiveFailure.AssignmentChanged);
        return request with { Product = target.Group, MainChoice = null };
    }

    // Resolve only the dialog's new additional packages under the existing
    // writer lease. The transfer journal then pins the resolved product ID.
    private static LocalArchiveImport ResolveAdditionalGroup(Metadata archive, LocalArchiveImport request)
    {
        if (request.Type == LocalArchivePackageType.MainGame || request.Product != null ||
            request.GameLink is not { IsValid: true } link)
            return request;
        var key = link.Key;
        if (key.Kind == LocalArchiveGameKind.Local && key.Archive == archive.Manifest.Archive &&
            Guid.TryParseExact(key.Id, "N", out var local) &&
            archive.Index.Products.TryGetValue(local, out var game) &&
            game.Packages.Any(package => package.Type == LocalArchivePackageType.MainGame))
            return request with { Product = game.Id, Title = game.Title };

        // A group containing a main game, unrelated links or legacy unlinked
        // packages is not inferred to be an organizational group for this key.
        var existing = archive.Manifest.Products.Where(product => product.Packages.Length > 0 &&
            product.Packages.All(package => package.Type != LocalArchivePackageType.MainGame &&
                package.GameLink is { IsValid: true } association && association.Key == key))
            .OrderBy(product => product.Packages.Min(package => package.RegisteredAt))
            .ThenBy(product => product.Id).FirstOrDefault();
        return existing != null ? request with { Product = existing.Id, Title = existing.Title }
            : request;
    }

    private static void ValidateImport(LocalArchiveImport request)
    {
        if (request.Companions.Length >= MaxPackageFiles || !Enum.IsDefined(request.Type) ||
            !IsLabel(request.Name, 256) || !OptionalLabel(request.Version, 256) || !OptionalLabel(request.Language, 64) ||
            !OptionalLabel(request.OriginHint, 256) || request.GameLink is { IsValid: false } ||
            request.Product == null && !IsLabel(request.Title, 256))
            throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);

        var entry = request.Selection.Entry;
        if (LocalArchiveZip.IsZip(entry.Path) != (request.Selection.ZipEntry != null) ||
            request.Selection.ZipEntry != null && !IsPath(request.Selection.ZipEntry))
            throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
        var selected = request.Companions.Prepend(entry).ToArray();
        var paths = selected.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        if (request.Selection.Transfer == null && selected.Any(file => !TransferPath(file.Path)))
            throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile);
        if (paths.Count != selected.Length || selected.Select(file => file.Stamp.Identity).Distinct().Count() != selected.Length)
            throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);

    }

    private static void ValidateParts(LocalArchiveImport request,
        (LocalArchivePartCandidate[] Candidates, bool LargeFolder) detected, HashSet<string> paths)
    {
        if (request.Selection.ZipEntry != null) return;
        var entry = request.Selection.Entry;
        var selectedBinNames = request.Companions.Where(part => Path.GetDirectoryName(part.Path) == Path.GetDirectoryName(entry.Path))
            .Select(part => Path.GetFileName(part.Path)).ToArray();
        var knownBinNames = selectedBinNames.Concat(detected.Candidates.Where(part => part.Suggested)
            .Select(part => Path.GetFileName(part.File.Path))).Distinct(StringComparer.Ordinal);
        if (request.Selection.Platform == LocalInstallPlatform.Windows &&
            (InstallerPartNames.FirstMissingNumber(Path.GetFileName(entry.Path), selectedBinNames) ??
             InstallerPartNames.FirstMissingNumber(Path.GetFileName(entry.Path), knownBinNames)) is { } missing)
            throw new LocalArchiveException(LocalArchiveFailure.MissingPart, missing);
        if (!request.ConfirmedParts && (detected.LargeFolder || detected.Candidates.Any(part => !paths.Contains(part.File.Path))))
            throw new LocalArchiveException(LocalArchiveFailure.UnconfirmedParts);

    }

    private static void ValidateZip(LocalArchiveImport request, string path, CancellationToken ct, bool validateContent = true,
        IReadOnlyList<string>? previousCompanions = null)
    {
        var companions = ZipCompanionPaths(request.Selection.Entry.Path, request.Companions.Select(part => part.Path));
        if (!LocalArchiveZip.Inspect(path, request.Selection.Entry.Stamp, ct, validateContent, request.Selection.ZipEntry,
                companions, previousCompanions).Any(entry =>
            entry.Path == request.Selection.ZipEntry && entry.Platform == request.Selection.Platform))
            throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, path);
    }

    private static string[] ZipCompanionPaths(string zip, IEnumerable<string> parts)
    {
        var paths = parts.Select(part =>
        {
            var relative = Path.GetRelativePath(Path.GetDirectoryName(zip) is { Length: > 0 } directory ? directory : ".", part);
            if (!TransferPath(relative)) throw new LocalArchiveException(LocalArchiveFailure.OutsideArchive, part);
            return relative;
        }).ToArray();
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
        return paths;
    }

    private async Task<LocalArchiveImportResult> RegisterAsync(Volume volume, Metadata archive, LocalArchiveImport request,
        IProgress<LocalArchiveProgress>? progress, CancellationToken ct, Guid? packageId = null, Guid? productId = null,
        IReadOnlyDictionary<string, string>? copiedHashes = null)
    {
        var entry = request.Selection.Entry;
        var selected = request.Companions.Prepend(entry).ToArray();
        var index = archive.Index;
        LocalArchiveProduct? product = null;
        if (request.Product is { } id && !index.Products.TryGetValue(id, out product))
            throw new LocalArchiveException(LocalArchiveFailure.UnknownProduct);
        var companions = request.Companions.Select(part => part.Path).Order(StringComparer.Ordinal).ToArray();
        if (index.Entries.TryGetValue(entry.Path, out var registered) && !registered.Companions.Order(StringComparer.Ordinal).SequenceEqual(companions))
            throw new LocalArchiveException(LocalArchiveFailure.DifferentPackage, entry.Path);

        var (newFiles, refreshedFiles, filesHashed, bytesHashed) = await RecordMembersAsync(volume, index, selected,
            progress, ct, copiedHashes).ConfigureAwait(false);

        VerifyFiles(volume, selected, ct);
        if (registered != null)
            throw new LocalArchiveException(LocalArchiveFailure.AlreadyRegistered, entry.Path);
        if (archive.Manifest.Files.Length + newFiles.Count > MaxFiles || index.Entries.Count >= MaxPackages ||
            product == null && archive.Manifest.Products.Length >= MaxProducts)
            throw new LocalArchiveException(LocalArchiveFailure.ArchiveTooLarge);

        var package = new LocalArchivePackage(packageId ?? Guid.NewGuid(), request.Type, request.Name, request.Selection.Platform,
            entry.Path, companions, DateTimeOffset.UtcNow, request.Version, request.Language, request.GameLink, request.OriginHint, request.Selection.ZipEntry);
        var products = archive.Manifest.Products;
        var updated = product == null ? new LocalArchiveProduct(productId ?? Guid.NewGuid(), request.Title!, [package])
            : product with { Packages = [.. product.Packages, package] };
        archive.Save(archive.Manifest with
        {
            Products = product == null ? [.. products, updated] : products.Select(value => value.Id == updated.Id ? updated : value).ToArray(),
            Files = [.. archive.Manifest.Files.Select(file => refreshedFiles.GetValueOrDefault(file.Path, file)), .. newFiles]
        }, () =>
        {
            _beforeManifestPublish?.Invoke();
            VerifyFiles(volume, selected, ct);
        });
        return new(updated.Id, package.Id, filesHashed, bytesHashed);
    }

    private static async Task<(List<LocalArchiveFile> NewFiles, Dictionary<string, LocalArchiveFile> RefreshedFiles, int FilesHashed, long BytesHashed)>
        RecordMembersAsync(Volume volume, LocalArchiveIndex index, LocalArchiveSelectionFile[] selected,
            IProgress<LocalArchiveProgress>? progress, CancellationToken ct, IReadOnlyDictionary<string, string>? copiedHashes = null)
    {
        var newFiles = new List<LocalArchiveFile>();
        var refreshedFiles = new Dictionary<string, LocalArchiveFile>(StringComparer.Ordinal);
        long total = 0;
        foreach (var file in selected)
        {
            if (file.Stamp.Size < 0 || total > long.MaxValue - file.Stamp.Size)
                throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
            total += file.Stamp.Size;
        }

        long processed = 0;
        long bytesHashed = 0;
        var filesHashed = 0;
        var medium = volume.Root.ReadExtFileSystemBinding();
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            foreach (var file in selected)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new(processed, total, file.Path));
                var observation = FileObservation(medium, file.Stamp);
                index.Files.TryGetValue(file.Path, out var previous);
                if (previous != null && previous.Bytes != file.Stamp.Size)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);
                if (observation == null || previous?.Observation != observation || previous?.Damaged == true)
                {
                    var digest = copiedHashes?.GetValueOrDefault(file.Path);
                    if (digest == null)
                    {
                        digest = await HashAsync(volume, file, buffer, processed, total, progress, ct).ConfigureAwait(false);
                        filesHashed++;
                        bytesHashed += file.Stamp.Size;
                    }
                    if (previous != null && previous.Sha256 != digest)
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);
                    if (previous == null)
                        newFiles.Add(new(file.Path, file.Stamp.Size, digest, observation,
                            RecordedStamp: file.Stamp, ParentIdentity: file.Parent));
                }
                if (previous != null && (previous.Damaged || previous.RecordedStamp != file.Stamp || previous.ParentIdentity != file.Parent))
                    refreshedFiles[file.Path] = previous with { Observation = observation, RecordedStamp = file.Stamp,
                        ParentIdentity = file.Parent, Damaged = false };
                processed += file.Stamp.Size;
                progress?.Report(new(processed, total, file.Path));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (newFiles, refreshedFiles, filesHashed, bytesHashed);
    }

    private static void VerifyMarker(Volume volume)
    {
        volume.Verify();
        try
        {
            if (volume.Root.ReadEntry(MetadataDirectory, out _) is not { } entry)
            {
                if (volume.Expected != null)
                    throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
                return;
            }
            using var metadata = volume.Root.OpenChildDirectory(MetadataDirectory, entry);
            var id = ReadIdentity(metadata, MarkerName) ?? throw new LocalArchiveException(LocalArchiveFailure.Damaged);
            if (volume.Expected != null && volume.Expected != id)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            throw new LocalArchiveException(LocalArchiveFailure.Damaged, inner: ex);
        }
    }

    private static (LocalArchivePartCandidate[] Candidates, bool LargeFolder) FindCompanions(Volume volume,
        LocalArchiveSelectionFile entry, LocalInstallPlatform platform, CancellationToken ct)
    {
        if (platform != LocalInstallPlatform.Windows)
            return ([], false);

        const int inspectionLimit = 8192;
        using var directory = OpenParent(volume, entry.Path, out var name);
        var names = directory.EnumerateNames().Take(inspectionLimit + 1).ToArray();
        ct.ThrowIfCancellationRequested();
        var location = Path.GetDirectoryName(entry.Path);
        var matches = InstallerPartNames.MatchCompanions(name, names);
        if (matches.Length >= MaxPackageFiles)
            throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails, entry.Path);
        var candidates = matches.Select(part =>
        {
            ct.ThrowIfCancellationRequested();
            var path = string.IsNullOrEmpty(location) ? part.Name : location + "/" + part.Name;
            return new LocalArchivePartCandidate(Observe(volume, path), part.Suggested);
        }).ToArray();
        return (candidates, names.Length > inspectionLimit);
    }

    private static LocalArchiveSelectionFile Observe(Volume volume, string path)
    {
        if (!IsPath(path))
            throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);
        try
        {
            using var parent = OpenParent(volume, path, out var name);
            return parent.ObserveFile(name) is { } stamp ? new(path, stamp, parent.Identity)
                : throw new LocalArchiveException(LocalArchiveFailure.MissingFile, path);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path, ex);
        }
    }

    private static string RelativePath(Volume volume, string selected)
    {
        if (!Path.IsPathFullyQualified(selected))
            throw new LocalArchiveException(LocalArchiveFailure.OutsideArchive, selected);
        var relative = Path.GetRelativePath(volume.Path, selected);
        if (relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new LocalArchiveException(LocalArchiveFailure.OutsideArchive, selected);
        return relative;
    }

    private static DirectoryHandle OpenParent(Volume volume, string path, out string name) =>
        OpenParent(volume.Root, path, out name);

    private static DirectoryHandle OpenParent(DirectoryHandle root, string path, out string name, bool create = false)
    {
        if (!IsPath(path))
            throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);
        var parts = path.Split('/');
        name = parts[^1];
        var parent = root.Duplicate();
        try
        {
            for (var index = 0; index < parts.Length - 1; index++)
            {
                var member = parent.ReadEntry(parts[index], out _);
                var child = member != null ? parent.OpenChildDirectory(parts[index], member.Value) :
                    create ? parent.CreateChildDirectory(parts[index]) :
                    throw new LocalArchiveException(LocalArchiveFailure.MissingFile, path);
                if (member == null) parent.Flush();
                parent.Dispose();
                parent = child;
            }
            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private static void VerifyFiles(Volume volume, LocalArchiveSelectionFile[] files, CancellationToken ct)
    {
        volume.Verify();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var current = Observe(volume, file.Path);
            if (current.Stamp != file.Stamp || file.Parent != null && current.Parent != file.Parent)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);
        }
    }

    private static string? FileObservation(string? medium, FileStamp stamp) => medium == null ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{medium}:{stamp.Identity.Inode}:{stamp.Size}:{stamp.ChangeSeconds}:{stamp.ChangeNanoseconds}:{stamp.WriteSeconds}:{stamp.WriteNanoseconds}"))));

    private static async Task<string> HashAsync(Volume volume, LocalArchiveSelectionFile file, byte[] buffer,
        long processed, long total, IProgress<LocalArchiveProgress>? progress, CancellationToken ct)
    {
        using var parent = OpenParent(volume, file.Path, out var name);
        using var stream = parent.OpenRegularFile(name, FileMode.Open, FileAccess.Read, file.Stamp.Identity, out _);
        if (parent.ObserveOpenedFile(stream) != file.Stamp)
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var clock = Stopwatch.StartNew();
        var remaining = file.Stamp.Size;
        while (remaining > 0)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
            if (count == 0)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);
            hash.AppendData(buffer, 0, count);
            remaining -= count;
            if (clock.ElapsedMilliseconds >= 80)
            {
                progress?.Report(new(processed + file.Stamp.Size - remaining, total, file.Path));
                clock.Restart();
            }
        }
        if (parent.ObserveOpenedFile(stream) != file.Stamp || parent.ObserveFile(name) != file.Stamp)
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
