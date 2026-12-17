using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogArchiveInventory
{
    internal const string ReceiptPrefix = ".retromind-gog-payload-v1-";
    internal const string MarkerPrefix = ".retromind-gog-";
    internal readonly record struct PackageKey(string Product, GogInstallPlatform Platform, string Revision);

    private sealed partial class Scan
    {
        private async Task ReadHistoricalAsync(Folder folder)
        {
            ct.ThrowIfCancellationRequested();
            var keys = folder.Files.Values.Where(file => file.Size == 0)
                .Select(file => TryReadPackageKey(file.Name, MarkerPrefix)).OfType<PackageKey>()
                .ToHashSet();
            var folderKey = TryReadFolderKey(folder.RelativePath);
            if (folderKey is { } knownFolder)
                keys.Add(knownFolder);

            foreach (var file in folder.Files.Values.Where(file =>
                file.Name.StartsWith(ReceiptPrefix, StringComparison.Ordinal) &&
                file.Name.EndsWith(".json", StringComparison.Ordinal)))
            {
                var revision = file.Name[ReceiptPrefix.Length..^".json".Length];
                if (!IsHash(revision))
                    continue;
                if (keys.Count == 0)
                    continue;

                var receipt = await ReadReceiptAsync(folder, file, revision).ConfigureAwait(false);
                var bindings = keys.Where(key => key.Revision == revision ||
                    key == folderKey && receipt?.Revision == key.Revision).ToArray();
                if (bindings.Length == 0)
                    continue;
                if (adoption?.IsImport == true && !bindings.Any(binding => adoption.IncludesCandidate(folder.RelativePath, binding.Product)))
                    continue;
                if (receipt == null)
                {
                    _readStatus = GogArchiveReadStatus.Partial;
                    foreach (var binding in bindings)
                        AddHistorical(folder, binding, GogArchiveEvidence.Unverified, [], []);
                    continue;
                }

                var names = receipt.Files.Select(part => part.Name).ToArray();
                if (IsIgnoredImport(folder.RelativePath, names) || adoption != null && !adoption.IncludesParts(names))
                    continue;
                if (adoption?.IsImport == true)
                {
                    bindings = bindings.Where(binding => adoption.IncludesInstaller(folder.RelativePath, binding.Product, names)).ToArray();
                    if (bindings.Length == 0)
                        continue;
                }
                if (bindings.Length == 1 && adoption?.PreviouslyRecordedHistory(folder.RelativePath, revision, receipt.Revision) is { } recorded &&
                    bindings.Any(binding => binding.Product == recorded.Assignment.ProductId && binding.Platform == recorded.Platform))
                {
                    if (folder.Packages.Any(package => package.RecordedReceipt?.GenerationId == recorded.GenerationId))
                        continue;
                    var product = _products.GetValueOrDefault(recorded.Assignment.ProductId) ??
                        new GogArchiveProduct(recorded.Assignment.ProductId, string.Empty, recorded.Assignment.BaseProductId);
                    var historical = new GogArchiveVariant(recorded.Platform, string.Empty, null, string.Empty, []);
                    folder.Packages.Add(new GogArchivePackageResult(product, historical, GogArchiveEvidence.Recorded,
                        recorded.Files.Select(part => new GogArchivePartResult(part.RelativePath, GogArchivePartStatus.Recorded, null))
                            .ToArray(), revision, RecordedReceipt: recorded));
                    continue;
                }

                var readParts = adoption?.IsImport != true || receipt.Files.All(part =>
                    folder.Files.TryGetValue(part.Name, out var file) && file.Size == part.Size);
                var parts = new List<GogArchivePartResult>(receipt.Files.Length);
                foreach (var part in receipt.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!folder.Files.TryGetValue(part.Name, out var local))
                    {
                        var status = folder.Skipped.Contains(part.Name)
                            ? GogArchivePartStatus.Unreadable : GogArchivePartStatus.Missing;
                        parts.Add(new GogArchivePartResult(part.Name, status, null));
                        continue;
                    }

                    if (!readParts && local.Size == part.Size)
                    {
                        parts.Add(new GogArchivePartResult(part.Name, GogArchivePartStatus.Unchecked, null));
                        continue;
                    }
                    if (local.Size != part.Size)
                    {
                        parts.Add(new GogArchivePartResult(part.Name, GogArchivePartStatus.WrongSize, null,
                            ExpectedSize: part.Size, ObservedSize: local.Size));
                        continue;
                    }
                    var digest = await ReadDigestAsync(folder, local).ConfigureAwait(false);
                    var matched = string.Equals(digest?.Sha256, part.Sha256, StringComparison.OrdinalIgnoreCase);
                    parts.Add(new GogArchivePartResult(part.Name, matched ? GogArchivePartStatus.Verified :
                        digest == null ? GogArchivePartStatus.Unreadable : GogArchivePartStatus.Different,
                        matched ? digest!.Sha256 : null, matched ? digest!.Stamp : null));
                }

                var evidence = parts.All(part => part.Status == GogArchivePartStatus.Verified)
                    ? GogArchiveEvidence.Historical : GogArchiveEvidence.IncompleteOrDamaged;
                var files = receipt.Files.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Size, null)).ToArray();
                foreach (var binding in bindings)
                    AddHistorical(folder, binding with { Revision = revision }, evidence, files, parts, receipt.Revision);
            }
        }

        private async Task<GogInstallerPayload?> ReadReceiptAsync(Folder folder, ArchiveFile file, string revision)
        {
            if (file.Size is <= 0 or > 262144)
                return null;

            var path = Path.Combine(folder.Directory.Path, file.Name);
            try
            {
                VerifyFile(folder, file, path);
                await using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, file.Identity);
                _receiptOpens++;
                var receipt = await GogInstallerPayload.ReadAsync(stream, ct).ConfigureAwait(false);
                VerifyFile(folder, file, path);
                if (receipt is not { Version: 1, Files.Length: > 0 } || receipt.PackageRevision != revision ||
                    receipt.Files.Any(part => part == null || !IsFileName(part.Name) || part.Size <= 0 || !IsHash(part.Sha256)) ||
                    receipt.Files.Select(part => part.Name).Distinct(FileSystemPathIdentity.Comparer).Count() != receipt.Files.Length)
                    return null;
                return receipt;
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return null;
            }
        }

        private void AddHistorical(Folder folder, PackageKey key, GogArchiveEvidence evidence,
            IReadOnlyList<GogArchiveFileMetadata> files, IReadOnlyList<GogArchivePartResult> parts, string? payloadRevision = null)
        {
            // V1 binds local bytes but does not encode the provider group, language, or version label.
            var product = _products.GetValueOrDefault(key.Product) ?? new GogArchiveProduct(key.Product, $"GOG {key.Product}", null);
            var variant = new GogArchiveVariant(key.Platform, string.Empty, null, string.Empty, files);
            folder.Packages.Add(new GogArchivePackageResult(product, variant, evidence, parts, key.Revision,
                LegacyPayloadRevision: payloadRevision, CheckedAt: evidence == GogArchiveEvidence.Historical &&
                    parts.All(part => part.Status == GogArchivePartStatus.Verified) ? DateTimeOffset.UtcNow : null));
        }

        private GogArchiveDirectoryResult BuildDirectory(Folder folder)
        {
            ct.ThrowIfCancellationRequested();
            var packages = folder.Packages.ToArray();
            var current = packages.Where(package => package.Evidence == GogArchiveEvidence.Current).ToArray();
            var proven = packages.Where(package => package.Evidence is GogArchiveEvidence.Current or GogArchiveEvidence.Historical)
                .Select(package => package.Product).DistinctBy(product => product.Id).ToArray();
            var ambiguousVariants = packages.Where(package => package.Evidence is
                    GogArchiveEvidence.Current or GogArchiveEvidence.Historical or GogArchiveEvidence.Recorded)
                .GroupBy(package => (Historical: package.LegacyRevision != null,
                    Names: string.Join('\0', package.Parts.Select(part => part.Name).Order(StringComparer.Ordinal))))
                .Where(group => group.Count() > 1).SelectMany(group => group).ToHashSet();
            if (ambiguousVariants.Count > 0)
                packages = packages.Select(package => ambiguousVariants.Contains(package)
                    ? package with { VariantAmbiguous = true } : package).ToArray();

            var candidateProducts = folder.SuggestedIds.Where(_products.ContainsKey).Select(id => _products[id])
                .Concat(packages.Select(package => package.Product)).DistinctBy(product => product.Id).ToArray();
            var mapping = (proven.Select(product => product.BaseProductId ?? product.Id).Distinct().Count(),
                current.Length, candidateProducts.Length) switch
            {
                (> 1, _, _) => GogArchiveMappingStatus.Ambiguous,
                (1, > 0, _) => GogArchiveMappingStatus.Verified,
                (1, _, _) => GogArchiveMappingStatus.Historical,
                (_, _, > 1) => GogArchiveMappingStatus.Ambiguous,
                (_, _, 1) => GogArchiveMappingStatus.Suggested,
                _ => GogArchiveMappingStatus.Unknown
            };
            var products = mapping is GogArchiveMappingStatus.Verified or GogArchiveMappingStatus.Historical
                ? proven : candidateProducts;
            var manualId = manual.GetValueOrDefault(folder.RelativePath);
            var chosen = GogInstallService.IsArchiveProductId(manualId)
                ? _products.GetValueOrDefault(manualId!) ?? new GogArchiveProduct(manualId!, $"GOG {manualId}", null)
                : null;

            var provenFiles = packages.Where(package => mapping != GogArchiveMappingStatus.Ambiguous &&
                    package.Evidence is GogArchiveEvidence.Current or GogArchiveEvidence.Historical && !package.VariantAmbiguous)
                .SelectMany(package => package.Parts.Select(part => part.Name))
                .ToHashSet(FileSystemPathIdentity.Comparer);
            var protectedFiles = folder.Files.Keys.Where(name => !provenFiles.Contains(name))
                .Concat(folder.Skipped).Order(FileSystemPathIdentity.Comparer).ToArray();
            return new GogArchiveDirectoryResult(folder.RelativePath, mapping, products, packages, protectedFiles, false, chosen);
        }

        private IReadOnlyList<GogArchiveDirectoryResult> BuildDirectories()
        {
            var results = _folders.Values.OrderBy(folder => folder.RelativePath, FileSystemPathIdentity.Comparer)
                .Select(BuildDirectory).ToArray();
            var repeated = results.Where(row => row.EffectiveMapping is GogArchiveMappingStatus.Verified or
                GogArchiveMappingStatus.Historical or GogArchiveMappingStatus.Manual)
                .SelectMany(row => row.EffectiveProducts.Select(product => product.Id))
                .GroupBy(id => id).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            return results.Select(row => row with
            {
                SharesProductWithAnotherDirectory = row.EffectiveProducts.Any(product => repeated.Contains(product.Id))
            }).ToArray();
        }
    }

    internal static PackageKey? TryReadFolderKey(string path)
    {
        var components = path.Split(Path.DirectorySeparatorChar);
        if (components.Length == 3 && GogInstallService.IsArchiveProductId(components[0]) &&
            ParsePlatform(components[1]) is { } platform && IsHash(components[2]))
            return new PackageKey(components[0], platform, components[2]);

        if (components.Length >= 3 && components[^2] == "Versions" && components[^1].EndsWith(')'))
        {
            var start = components[^1].LastIndexOf(" (", StringComparison.Ordinal);
            if (start >= 0)
                return TryReadPackageKey(components[^1][(start + 2)..^1], string.Empty);
        }
        return null;
    }

    internal static PackageKey? TryReadPackageKey(string name, string prefix)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var parts = name[prefix.Length..].Split('-');
        if (parts.Length != 3 || !GogInstallService.IsArchiveProductId(parts[0]) ||
            ParsePlatform(parts[1]) is not { } platform || !IsHash(parts[2]))
            return null;
        return new PackageKey(parts[0], platform, parts[2]);
    }

    private static GogInstallPlatform? ParsePlatform(string value) => value switch
    {
        "windows" => GogInstallPlatform.Windows,
        "linux" => GogInstallPlatform.Linux,
        _ => null
    };

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsFileName(string? name) => !string.IsNullOrWhiteSpace(name) &&
        name is not ("." or "..") && name.IndexOfAny(['/', '\\', '\0']) < 0 &&
        !name.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase);
}
