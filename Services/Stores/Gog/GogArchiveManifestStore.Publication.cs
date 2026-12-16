using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private static bool SamePendingReceipt(GogArchivePackageReceipt? current, GogArchivePackageReceipt expected) =>
        current is { Pending: not null } && current.GenerationId == expected.GenerationId &&
        current.Pending == expected.Pending && current.SourceIdentity == expected.SourceIdentity &&
        current.VerifiedUtc == expected.VerifiedUtc && current.Files.SequenceEqual(expected.Files);

    private static string SelectPublicationDirectory(GogArchiveManifestSnapshot manifest,
        GogArchiveAssignment assignment, LinuxFileSystemHelper.DirectoryHandle parent, GogInstallerPackage package,
        string payloadRevision, IReadOnlyList<string> names, IReadOnlyList<GogArchivePackageReceipt> receipts,
        IReadOnlyList<GogArchivePackageReceipt> pending)
    {
        var assigned = assignment.RelativePath;
        var documented = receipts.Concat(pending).ToArray();
        // Keep historical paths reserved as well. A reappearing file could otherwise
        // invalidate the evidence for an earlier removal.
        var reserved = documented.Where(receipt => receipt.SourceDirectory == assigned)
            .SelectMany(receipt => receipt.Files.Select(file => file.RelativePath))
            .Concat(manifest.Assignments.SelectMany(entry => entry.BoundInstallers)
                .Where(reference => reference.Directory == assigned).Select(reference => reference.FileName))
            .Concat(manifest.IgnoredImports.Where(ignore => ignore.Directory == assigned).SelectMany(ignore => ignore.Files))
            .Concat(JournaledOriginalRemovals(receipts).Where(original => original.Key.Installer.Directory == assigned)
                .SelectMany(original => original.Files))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.All(name => !reserved.Contains(name) && parent.ReadEntry(name, out _) == null))
            return assigned;

        var version = ReadableComponent(package.Version, "Installer");
        var platform = package.Platform == GogInstallPlatform.Windows ? "Windows" : "Linux";
        var language = ReadableComponent(package.Language, "und");
        var revision = payloadRevision[..8];
        var preferred = new[] { $"{version} ({platform})", $"{version} ({platform} - {language})",
            $"{version} ({platform} - {language} - {revision})" };
        foreach (var name in preferred)
            if (Available(name))
                return FromDirectory(assigned, name);

        for (var index = 2; index <= 10000; index++)
        {
            var name = $"{version} ({platform} - {language} - {revision} - {index})";
            if (Available(name))
                return FromDirectory(assigned, name);
        }

        throw new IOException("No free GOG archive directory could be found for the installer set.");

        bool Available(string name)
        {
            var path = FromDirectory(assigned, name);
            return IsRelativeDirectory(path) && parent.ReadEntry(name, out _) == null &&
                !documented.Any(receipt => FileSystemPathIdentity.Equals(receipt.SourceDirectory, path)) &&
                !manifest.Assignments.Any(entry => FileSystemPathIdentity.Equals(entry.RelativePath, path)) &&
                !manifest.IgnoredImports.Any(ignore => FileSystemPathIdentity.Equals(ignore.Directory, path));
        }
    }

    private static string ReadableComponent(string? value, string fallback)
    {
        var name = PrefixPathHelper.SanitizePrefixFolderName(string.IsNullOrWhiteSpace(value) ? fallback : value);
        var text = new StringBuilder();
        var length = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            length += rune.Utf8SequenceLength;
            if (length > 72)
                break;
            text.Append(rune.ToString());
        }
        var result = text.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(result) || IsReserved(result) ? fallback : result;
    }

    internal static bool IsUnpublishedArchivePath(IReadOnlyList<GogArchiveReceiptIssue> issues, string directory,
        IEnumerable<string> names) =>
        issues.Any(issue => issue.Pending is { } pending
            ? FileSystemPathIdentity.Equals(pending.SourceDirectory, directory) &&
                names.Any(name => pending.Files.Any(part =>
                    StringComparer.OrdinalIgnoreCase.Equals(part.RelativePath, name)))
            : MayBeDamagedPublication(issue) && ContainsDirectory(ParentOf(issue.RelativePath), directory));

    private static bool MayBeDamagedPublication(GogArchiveReceiptIssue issue)
    {
        var name = Path.GetFileName(issue.RelativePath);
        return IsReceiptName(name) && IsHex(name[GogArchivePackageReceipt.Prefix.Length..^5], 64) &&
            issue.Problem is GogArchiveReceiptProblem.Damaged or GogArchiveReceiptProblem.Conflicting or
                GogArchiveReceiptProblem.UnsupportedVersion or GogArchiveReceiptProblem.Unsafe or GogArchiveReceiptProblem.ForeignArchive;
    }

    internal static ILookup<string, string> PendingParts(IEnumerable<GogArchiveReceiptIssue> issues) =>
        issues.Where(issue => issue.Pending != null)
            .SelectMany(issue => issue.Pending!.Files.Select(part => (issue.Pending.SourceDirectory, part.RelativePath)))
            .ToLookup(part => part.SourceDirectory, part => part.RelativePath, FileSystemPathIdentity.Comparer);

    // Older layouts can still be found by path. Consult the containing receipt
    // scopes before accepting such a candidate, while the caller holds archive use.
    internal sealed class LegacyArchiveLookup(GogArchiveVolume volume, CancellationToken ct) : IDisposable
    {
        private readonly Archive _archive = Open(volume);
        private readonly Dictionary<string, List<GogArchiveReceiptIssue>> _scopes = new(StringComparer.Ordinal);

        internal bool IsProtected(string directory, IReadOnlyList<string> names)
        {
            volume.VerifyPath(directory);
            if (LinuxFileSystemHelper.ReadEntryIdentity(directory) == null)
                return false;
            var relative = Path.GetRelativePath(volume.Root, directory);
            if (!IsRelativeDirectory(relative))
                return true;
            for (var scope = relative; ; scope = ParentOf(scope))
            {
                if (!_scopes.TryGetValue(scope, out var issues))
                {
                    issues = [];
                    ReadPackagesInDirectory(_archive, scope, [], issues, ct);
                    _scopes.Add(scope, issues);
                }
                if (IsUnpublishedArchivePath(issues, relative, names))
                    return true;
                if (scope == ".")
                    return false;
            }
        }

        public void Dispose() => _archive.Dispose();
    }
}
