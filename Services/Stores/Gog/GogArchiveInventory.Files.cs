using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogArchiveInventory
{
    internal static bool LooksLikeInstaller(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".exe" or ".bin" or ".sh" or ".run" or ".msi";

    private sealed partial class Scan
    {
        private const long CatalogSizeUnit = 1024L * 1024;

        private sealed record ArchiveFile(string Name, long Size, DateTime WriteTime,
            LinuxFileSystemHelper.EntryIdentity Identity);
        private sealed record Digest(string Md5, string Sha256, LinuxFileSystemHelper.FileStamp Stamp);

        private sealed class Folder(string relativePath, StoreDirectoryDeletionHelper.DirectoryIdentity directory)
        {
            internal string RelativePath { get; } = relativePath;
            internal StoreDirectoryDeletionHelper.DirectoryIdentity Directory { get; } = directory;
            internal Dictionary<string, ArchiveFile> Files { get; } = new(FileSystemPathIdentity.Comparer);
            internal List<ArchiveFile> IgnoredFiles { get; } = [];
            internal List<string> Skipped { get; } = [];
            internal List<GogArchivePackageResult> Packages { get; } = [];
            internal List<(GogArchiveProduct Product, GogArchiveVariant Variant, bool Consistent)> Candidates { get; } = [];
            internal HashSet<string> SuggestedIds { get; } = new(StringComparer.Ordinal);
            internal Dictionary<string, Digest?> Digests { get; } = new(FileSystemPathIdentity.Comparer);
            internal HashSet<string> ImportDirectoryHints { get; } = new(StringComparer.Ordinal);
            internal bool ImportDirectoryHintExact { get; set; }
            internal HashSet<string> ImportMarkers { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> ImportReceipts { get; } = new(StringComparer.Ordinal);
            internal bool ImportReceiptsCoveredByManagedInstallers { get; set; }
            internal List<HashSet<string>> ImportNameHints { get; } = [];
            internal HashSet<string> ImportExactNames { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> ImportStrongNames { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> ImportUnmatchedInstallerTitles { get; } = new(StringComparer.Ordinal);
            internal Dictionary<string, ImportFileHint> ImportFileHints { get; } = new(FileSystemPathIdentity.Comparer);
            internal Dictionary<string, HashSet<string>> ImportReceiptFiles { get; } = new(FileSystemPathIdentity.Comparer);
            internal void AddReceiptPart(string name, string productId)
            {
                if (!ImportReceiptFiles.TryGetValue(name, out var products))
                    ImportReceiptFiles.Add(name, products = new(StringComparer.Ordinal));
                products.Add(productId);
            }
        }

        private sealed record ImportFileHint(HashSet<string> Products, string? StrongProduct, string[] UnmatchedStems,
            IReadOnlySet<string>? ExactProducts = null);

        private void Enumerate(Func<string, bool>? includeDirectory = null, List<GogArchiveScanGap>? gaps = null)
        {
            Report(GogArchiveScanPhase.Enumerating, true);
            var pending = new Stack<string>();
            pending.Push(_root.Path);
            while (pending.TryPop(out var path))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(_root.Path, path);
                if (includeDirectory?.Invoke(relative) == false)
                    continue;
                try
                {
                    VerifyFolder(path);
                    var folder = new Folder(relative, StoreDirectoryDeletionHelper.CaptureDirectory(path));
                    _folders.Add(relative, folder);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                    {
                        ct.ThrowIfCancellationRequested();
                        AddEntry(folder, entry, pending, gaps);
                        Report(GogArchiveScanPhase.Enumerating);
                    }
                }
                catch (Exception ex) when (path != _root.Path && IsReadError(ex))
                {
                    _readStatus = GogArchiveReadStatus.Partial;
                    gaps?.Add(new(relative, ex is UnauthorizedAccessException
                        ? GogArchiveScanGapReason.AccessDenied : GogArchiveScanGapReason.UnreadableFolder));
                }
            }
        }

        private void AddEntry(Folder folder, string path, Stack<string> pending, List<GogArchiveScanGap>? gaps)
        {
            var name = Path.GetFileName(path);
            try
            {
                var identity = LinuxFileSystemHelper.ReadEntryIdentity(path, out var links);
                if (identity is { IsDirectory: true } directory && directory.MountId == _root.Entry.MountId)
                {
                    if (name.StartsWith(".incoming-", StringComparison.Ordinal) &&
                        Guid.TryParseExact(name.AsSpan(".incoming-".Length), "N", out _))
                    {
                        folder.Skipped.Add(name);
                        return;
                    }
                    pending.Push(path);
                    return;
                }

                _files++;
                if (identity is not { IsRegularFile: true } regular || regular.MountId != _root.Entry.MountId || links != 1)
                {
                    folder.Skipped.Add(name);
                    _readStatus = GogArchiveReadStatus.Partial;
                    gaps?.Add(new(Path.GetRelativePath(_root.Path, path), identity is { } entry && entry.MountId != _root.Entry.MountId
                        ? GogArchiveScanGapReason.OtherVolume : GogArchiveScanGapReason.UnsafeEntry));
                    return;
                }

                var info = new FileInfo(path);
                folder.Files.Add(name, new ArchiveFile(name, info.Length, info.LastWriteTimeUtc, regular));
                if (LooksLikeInstaller(name))
                    _installerCandidates++;
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                folder.Skipped.Add(name);
                _readStatus = GogArchiveReadStatus.Partial;
                gaps?.Add(new(Path.GetRelativePath(_root.Path, path), ex is UnauthorizedAccessException
                    ? GogArchiveScanGapReason.AccessDenied : GogArchiveScanGapReason.UnreadableEntry));
            }
        }

        private void IndexCandidateSizes()
        {
            foreach (var folder in _folders.Values)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var file in folder.Files.Values.Where(file => LooksLikeInstaller(file.Name)))
                {
                    IndexSize(_sizes, file.Size, folder);
                    // GOG catalog entries can use whole MiB instead of exact lengths.
                    var remainder = file.Size % CatalogSizeUnit;
                    if (remainder == 0)
                        continue;
                    if (file.Size > remainder)
                        IndexSize(_roundedSizes, file.Size - remainder, folder);
                    var increment = CatalogSizeUnit - remainder;
                    if (long.MaxValue - file.Size >= increment)
                        IndexSize(_roundedSizes, file.Size + increment, folder);
                }
            }
        }

        private static void IndexSize(Dictionary<long, HashSet<Folder>> index, long size, Folder folder)
        {
            if (!index.TryGetValue(size, out var folders))
                index.Add(size, folders = []);
            folders.Add(folder);
        }

        private void VerifyFolder(string path)
        {
            if (_volume != null)
                _volume.VerifyPath(path);
            else
                StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(_root, path);
        }

        private void VerifyFile(Folder folder, ArchiveFile file, string path)
        {
            VerifyFolder(folder.Directory.Path);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(folder.Directory, path, singleLink: true) != file.Identity)
                throw new IOException("An archive file changed during inventory.");
            var info = new FileInfo(path);
            if (info.Length != file.Size || info.LastWriteTimeUtc != file.WriteTime)
                throw new IOException("An archive file changed during inventory.");
        }

        private async Task<Digest?> ReadDigestAsync(Folder folder, ArchiveFile file)
        {
            var path = Path.Combine(folder.Directory.Path, file.Name);
            try
            {
                VerifyFile(folder, file, path);
                using var directory = new LinuxFileSystemHelper.DirectoryHandle(folder.Directory.Path, folder.Directory.Entry);
                var stamp = directory.ObserveFile(file.Name);
                if (stamp == null || stamp.Value.Identity != file.Identity || stamp.Value.Size != file.Size)
                    throw new IOException("An archive file changed before hashing.");
                if (folder.Digests.TryGetValue(file.Name, out var cached))
                    return cached?.Stamp == stamp ? cached : null;

                if (adoption?.IsImport == true && importHttp != null)
                    importHttp.LastInstaller = (folder.RelativePath, file.Name);
                await using var stream = directory.OpenRegularFile(file.Name, FileMode.Open, FileAccess.Read, file.Identity, out _);
                if (directory.ObserveOpenedFile(stream) != stamp)
                    throw new IOException("An archive file changed while opening it.");
                _installerOpens++;
                _hashPasses++;
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    long remaining = file.Size;
                    while (remaining > 0)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct)
                            .ConfigureAwait(false);
                        if (read == 0)
                            throw new EndOfStreamException();
                        remaining -= read;
                        _bytesRead += read;
                        sha256.AppendData(buffer, 0, read);
                        md5.AppendData(buffer, 0, read);
                        var firstBlockOfLargeAdoption = adoption != null && file.Size > buffer.Length &&
                            remaining == file.Size - read;
                        Report(GogArchiveScanPhase.Verifying, _bytesRead == read || firstBlockOfLargeAdoption);
                    }
                    VerifyFile(folder, file, path);
                    if (directory.ObserveOpenedFile(stream) != stamp || directory.ObserveFile(file.Name) != stamp)
                        throw new IOException("An archive file changed while hashing it.");
                    var digest = new Digest(Convert.ToHexString(md5.GetHashAndReset()),
                        Convert.ToHexString(sha256.GetHashAndReset()), stamp.Value);
                    folder.Digests.Add(file.Name, digest);
                    return digest;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                _readStatus = GogArchiveReadStatus.Partial;
                folder.Digests[file.Name] = null;
                return null;
            }
        }

        private void IndexProductHints()
        {
            var byTitle = _products.Values.Where(product => !product.Title.Equals($"GOG {product.Id}", StringComparison.Ordinal))
                .GroupBy(product => SearchKey(product.Title))
                .Where(group => group.Key.Length > 0)
                .ToDictionary(group => group.Key, group => group.Select(product => product.Id).ToArray(), StringComparer.Ordinal);
            foreach (var folder in _folders.Values)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var component in folder.RelativePath.Split(Path.DirectorySeparatorChar))
                {
                    if (TryReadFolderId(component) is { } id && _products.ContainsKey(id))
                        AddHint(folder, id);
                    if (byTitle.TryGetValue(SearchKey(component), out var matches))
                        foreach (var match in matches)
                            AddHint(folder, match);
                }

                foreach (var file in folder.Files.Keys)
                {
                    if (TryReadPackageKey(file, MarkerPrefix) is { } marker && _products.ContainsKey(marker.Product))
                        AddHint(folder, marker.Product);
                    var stem = Path.GetFileNameWithoutExtension(file);
                    if (stem.StartsWith("setup_", StringComparison.OrdinalIgnoreCase) ||
                        stem.StartsWith("gog_", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = SearchKey(stem[(stem.IndexOf('_') + 1)..]);
                        // Filename prefixes serve only as hints. Limit the search to separators in the name.
                        while (key.Length > 0)
                        {
                            if (byTitle.TryGetValue(key, out var names))
                                foreach (var id in names)
                                    AddHint(folder, id);
                            var split = key.LastIndexOf(' ');
                            key = split < 0 ? string.Empty : key[..split];
                        }
                    }
                }

                if (manual.GetValueOrDefault(folder.RelativePath) is { } productId && _products.ContainsKey(productId))
                    AddHint(folder, productId);
            }
        }

        private void AddHint(Folder folder, string id)
        {
            folder.SuggestedIds.Add(id);
            if (!_productHints.TryGetValue(id, out var folders))
                _productHints.Add(id, folders = []);
            folders.Add(folder);
        }

        private HashSet<Folder> FindCandidates(GogArchiveProduct product, GogInstallService.ArchiveGroup group)
        {
            var result = new HashSet<Folder>();
            if (_productHints.TryGetValue(product.Id, out var hinted))
                result.UnionWith(hinted.Where(folder => folder.Files.Keys.Any(LooksLikeInstaller)));
            if (product.BaseProductId is { } baseId && _productHints.TryGetValue(baseId, out var baseFolders))
                result.UnionWith(baseFolders.Where(folder => folder.Files.Keys.Any(LooksLikeInstaller)));
            foreach (var part in group.Parts)
            {
                if (part.Size is not > 0)
                    continue;
                if (_sizes.TryGetValue(part.Size.Value, out var exact))
                    result.UnionWith(exact);
                if (_roundedSizes.TryGetValue(part.Size.Value, out var rounded))
                    result.UnionWith(rounded);
            }
            return result;
        }

        private async Task CompareCurrentAsync(Folder folder, GogArchiveProduct product, GogArchiveVariant variant,
            bool consistent)
        {
            ct.ThrowIfCancellationRequested();
            var expectedNames = variant.Files.Select(file => file.Name).OfType<string>().ToArray();
            if (!expectedNames.Any(folder.Files.ContainsKey) && !expectedNames.Any(folder.Skipped.Contains))
                return;

            var distinct = expectedNames.Distinct(FileSystemPathIdentity.Comparer).Count() == variant.Files.Count;
            var canVerify = consistent && distinct && variant.Language.Length > 0 &&
                variant.Files.All(file => file.Md5 != null);
            if (canVerify && adoption?.PreviouslyRecorded(folder.RelativePath, product, variant) is { } recorded)
            {
                if (!folder.Packages.Any(package => package.RecordedReceipt?.GenerationId == recorded.GenerationId))
                    folder.Packages.Add(RecordedPackage(product, variant, recorded));
                return;
            }
            if (adoption?.IsImport == true && folder.Packages.Any(package =>
                package.RecordedReceipt is { Evidence: GogArchiveReceiptEvidence.Historical } historical &&
                historical.Assignment.ProductId == product.Id && historical.Platform == variant.Platform &&
                historical.Files.Length == variant.Files.Count &&
                historical.Files.All(file => expectedNames.Contains(file.RelativePath, FileSystemPathIdentity.Comparer))))
                return;

            // A complete set is required for publication. In the import, do not read healthy
            // parts of a set already ruled out by missing names, metadata or an exact size mismatch.
            var readParts = adoption?.IsImport != true || canVerify && variant.Files.All(part =>
                folder.Files.TryGetValue(part.Name!, out var file) && file.Size > 0 &&
                (part.Size == null || part.Size == file.Size));
            var parts = new List<GogArchivePartResult>(variant.Files.Count);
            foreach (var part in variant.Files)
            {
                if (part.Name is not { } name)
                {
                    parts.Add(new GogArchivePartResult(part.Id ?? "?", GogArchivePartStatus.NoProviderDigest, null));
                    continue;
                }

                if (!folder.Files.TryGetValue(name, out var file))
                {
                    var status = folder.Skipped.Contains(name) ? GogArchivePartStatus.Unreadable : GogArchivePartStatus.Missing;
                    parts.Add(new GogArchivePartResult(name, status, null));
                    continue;
                }

                if (part.Md5 == null || !consistent || !distinct)
                {
                    parts.Add(new GogArchivePartResult(name, GogArchivePartStatus.NoProviderDigest, null));
                    continue;
                }

                if (file.Size <= 0 || part.Size is > 0 && part.Size != file.Size)
                {
                    parts.Add(new GogArchivePartResult(name, GogArchivePartStatus.WrongSize, null,
                        ExpectedSize: part.Size, ObservedSize: file.Size));
                    continue;
                }

                if (!readParts)
                {
                    parts.Add(new GogArchivePartResult(name, GogArchivePartStatus.Unchecked, null));
                    continue;
                }
                var digest = await ReadDigestAsync(folder, file).ConfigureAwait(false);
                var matched = digest != null && digest.Md5 == part.Md5;
                parts.Add(new GogArchivePartResult(name, matched ? GogArchivePartStatus.Verified :
                    digest == null ? GogArchivePartStatus.Unreadable : GogArchivePartStatus.Different,
                    matched ? digest!.Sha256 : null, matched ? digest!.Stamp : null));
            }

            var evidence = parts.Any(part => part.Status is GogArchivePartStatus.Missing or GogArchivePartStatus.Unreadable)
                ? GogArchiveEvidence.IncompleteOrDamaged
                : parts.Any(part => part.Status is GogArchivePartStatus.Different or GogArchivePartStatus.WrongSize)
                    ? GogArchiveEvidence.DifferentFromCurrent :
                canVerify && parts.All(part => part.Status == GogArchivePartStatus.Verified)
                    ? GogArchiveEvidence.Current : GogArchiveEvidence.Unverified;
            folder.Packages.Add(new GogArchivePackageResult(product, variant, evidence, parts.Distinct().ToArray(),
                CheckedAt: evidence == GogArchiveEvidence.Current ? DateTimeOffset.UtcNow : null));
        }

        private void AddRecordedImportPackages(Folder folder)
        {
            foreach (var receipt in adoption!.RecordedForImport(folder.RelativePath))
            {
                var product = _products.GetValueOrDefault(receipt.Assignment.ProductId) ??
                    new GogArchiveProduct(receipt.Assignment.ProductId, receipt.Assignment.ProductTitle ??
                        $"GOG {receipt.Assignment.ProductId}", receipt.Assignment.BaseProductId);
                var variant = new GogArchiveVariant(receipt.Platform, receipt.Language ?? string.Empty,
                    receipt.GroupId, receipt.VersionLabel ?? string.Empty, receipt.Files.Select(file =>
                        new GogArchiveFileMetadata(null, file.RelativePath, file.ProviderSize, file.ProviderMd5)).ToArray());
                folder.Packages.Add(RecordedPackage(product, variant, receipt));
                RememberPackageDigests(folder, receipt);
            }
            foreach (var receipt in adoption.UnchangedInFolder(folder.RelativePath))
                RememberPackageDigests(folder, receipt);
        }

        private static void RememberPackageDigests(Folder folder, GogArchivePackageReceipt receipt)
        {
            foreach (var part in receipt.Files)
                if (part.ProviderMd5 is { } md5)
                    folder.Digests.TryAdd(part.RelativePath, new Digest(md5, part.Sha256, part.FileIdentity));
        }

        private static GogArchivePackageResult RecordedPackage(GogArchiveProduct product, GogArchiveVariant variant,
            GogArchivePackageReceipt receipt) => new(product, variant, GogArchiveEvidence.Recorded,
            receipt.Files.Select(part => new GogArchivePartResult(part.RelativePath, GogArchivePartStatus.Recorded, null)).ToArray(),
            LegacyRevision: receipt.Evidence == GogArchiveReceiptEvidence.Historical ? receipt.PackageRevision : null,
            RecordedReceipt: receipt);

        private static string SearchKey(string value)
        {
            var result = new StringBuilder(value.Length);
            var separator = false;
            foreach (var character in value)
            {
                if (!char.IsLetterOrDigit(character))
                {
                    separator = result.Length > 0;
                    continue;
                }
                if (separator)
                    result.Append(' ');
                result.Append(char.ToLowerInvariant(character));
                separator = false;
            }
            return result.ToString();
        }

        private static string? TryReadFolderId(string name)
        {
            if (GogInstallService.IsArchiveProductId(name))
                return name;
            var start = name.LastIndexOf(" (", StringComparison.Ordinal);
            if (start < 0 || !name.EndsWith(')'))
                return null;
            var suffix = name[(start + 2)..^1];
            return GogInstallService.IsArchiveProductId(suffix) ? suffix : null;
        }
    }
}
