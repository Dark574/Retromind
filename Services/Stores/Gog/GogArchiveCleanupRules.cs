using System;
using System.Collections.Generic;
using System.Linq;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Services.Stores.Gog.GogArchiveStructure;

namespace Retromind.Services.Stores.Gog;

// Shared by the preview, publication and removal paths. Each index belongs to its caller's receipt set.
internal static class GogArchiveCleanupRules
{
    internal static HashSet<(string Directory, string File)> IgnoredPaths(GogArchiveOverview overview) =>
        overview.Manifest.IgnoredImports.SelectMany(item => item.Files.Select(name => (item.Directory, name)))
            .ToHashSet(new CleanupPathComparer());

    internal static ArchiveFileReferences IndexFiles(GogArchiveOverview overview)
    {
        var references = new ArchiveFileReferences();
        foreach (var receipt in overview.Receipts)
        {
            var removed = receipt.HasRemoval ? receipt.RemovedPartIndices.ToHashSet() : null;
            for (var i = 0; i < receipt.Files.Length; i++)
            {
                var file = receipt.Files[i];
                references.Add(receipt.GenerationId, FromDirectory(receipt.SourceDirectory, file.RelativePath),
                    file.FileIdentity.Identity, removed?.Contains(i) != true, removed?.Count == receipt.Files.Length);
            }
        }
        return references;
    }

    internal static HashSet<string> CleanupProtectedReplacements(IEnumerable<GogArchivePackageReceipt> receipts)
    {
        var protectedGenerations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var receipt in receipts)
        {
            if (receipt.Cleanup is { HasRemoval: true } progress && !receipt.IsFullyRemoved)
                protectedGenerations.Add(progress.Replacement);
            if (receipt.RemovalHistory is { Replacement: { } replacement } && !receipt.IsFullyRemoved)
                protectedGenerations.Add(replacement);
        }
        return protectedGenerations;
    }

    internal static bool IsVerifiedImport(GogArchivePackageReceipt receipt) =>
        receipt.Origin == GogArchiveReceiptOrigin.Adopted && receipt.Evidence == GogArchiveReceiptEvidence.Provider &&
        receipt.SourceIdentity != null && !string.IsNullOrWhiteSpace(receipt.GroupId) &&
        receipt.Files.Count(part => IsInstallerEntry(part.RelativePath)) == 1;

    internal static bool IsSuppressed(GogArchivePackageReceipt receipt,
        IReadOnlyDictionary<GogArchiveSuppressionKey, GogArchiveSuppression>? suppressions) =>
        suppressions == null || receipt.Files.Any(part => IsInstallerEntry(part.RelativePath) &&
            suppressions.ContainsKey(new(receipt.Assignment.ProductId, new(receipt.SourceDirectory, part.RelativePath))));

    internal static bool HasOrderedReplacement(GogArchivePackageReceipt current, GogArchivePackageReceipt previous) =>
        GogArchivePublicationVersionComparer.Compare(current.VersionLabel, previous.VersionLabel) > 0 &&
        !ByteEvidence(current).SequenceEqual(ByteEvidence(previous));

    internal static IEnumerable<(string Sha256, long Size)> ByteEvidence(GogArchivePackageReceipt value) => value.Files
        .Select(part => (Sha256: part.Sha256.ToUpperInvariant(), part.Size))
        .OrderBy(part => part.Sha256, StringComparer.Ordinal).ThenBy(part => part.Size);

    internal sealed class CleanupPathComparer : IEqualityComparer<(string Directory, string File)>
    {
        public bool Equals((string Directory, string File) left, (string Directory, string File) right) =>
            StringComparer.OrdinalIgnoreCase.Equals(left.Directory, right.Directory) &&
            StringComparer.OrdinalIgnoreCase.Equals(left.File, right.File);

        public int GetHashCode((string Directory, string File) path) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(path.Directory),
                StringComparer.OrdinalIgnoreCase.GetHashCode(path.File));
    }
}
