using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogArchiveInventory
{
    private sealed partial class Scan
    {
        private IReadOnlyList<GogArchiveVerificationOffer> FindNewerOffers(GogArchiveAdoptionItem item)
        {
            if (!_metadata.TryGetValue(item.ProductId, out var metadata))
                return [];
            var entryPoints = item.LocalFiles.Where(name => LooksLikeInstaller(name) && !IsPart(name)).Take(2).ToArray();
            if (entryPoints is not [var entry] ||
                NumericInstallerVersion(GogArchiveImportNames.ReadInstallerTitles(entry, item.ProductTitle).DisplayVersion) is not { } current)
                return [];
            var platform = entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
            return metadata.Groups.Where(group => group.Platform == platform && group.Language.Length > 0 && group.HasConsistentFileList &&
                    NumericInstallerVersion(group.Version) is { } offered && offered > current)
                .Select(group => new GogArchiveVerificationOffer(group.Platform, group.Language, group.Version)).Distinct().ToArray();

            static Version? NumericInstallerVersion(string? label)
            {
                if (string.IsNullOrWhiteSpace(label))
                    return null;
                var number = label.Trim();
                if (number[0] is 'v' or 'V')
                    number = number[1..];
                // Compare strictly higher dotted numbers. Equal numbers with different suffixes have no inferred order.
                if (number.Length > 0 && char.IsAsciiLetter(number[^1]))
                    number = number[..^1];
                return Version.TryParse(number, out var parsed)
                    ? new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0)) : null;
            }
        }

        private IReadOnlyList<string> FindBoundInstallerFiles(GogArchiveInstallerReference reference,
            ILookup<string, GogArchiveInstallerReference> bound)
        {
            if (!_folders.TryGetValue(reference.Directory, out var folder))
                return [];
            if (folder.Skipped.Contains(reference.FileName))
                return [reference.FileName];
            if (!folder.Files.ContainsKey(reference.FileName))
                return [];
            // These are local display names only. Publication still requires a provider or historical package match.
            return ImportSets(folder, bound).Select(set => set.Installer)
                .FirstOrDefault(installer => installer?.Reference == reference)?.Files ?? [reference.FileName];
        }

        private IEnumerable<(Folder Folder, GogArchiveLocalInstallerSet? Installer, bool Shared, bool CanUseFolderHint,
            bool UnassignedExecutable)> ImportSets(Folder directory, ILookup<string, GogArchiveInstallerReference> bound,
            bool includeAdditionalExecutables = false)
        {
            var files = directory.Files.Values.Where(file => LooksLikeInstaller(file.Name))
                .OrderBy(file => file.Name, FileSystemPathIdentity.Comparer).ToArray();
            var primary = files.Where(file => !IsPart(file.Name)).ToArray();
            var selected = bound[directory.RelativePath].Select(reference => reference.FileName)
                .ToHashSet(FileSystemPathIdentity.Comparer);
            var recognizable = primary.Where(IsRecognizable).ToArray();
            var hasIgnoredInstaller = recognizable.Length == 0 &&
                directory.IgnoredFiles.Any(file => !IsPart(file.Name) && IsRecognizable(file));
            var additional = recognizable.Length > 0 || hasIgnoredInstaller
                ? primary.Except(recognizable).Where(file => file.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToArray() : [];
            // Only the recognized entries participate in grouping and receive folder hints.
            if (recognizable.Length != 0)
                primary = recognizable;
            else if (hasIgnoredInstaller)
                primary = primary.Except(additional).ToArray();
            var groups = primary.ToDictionary(file => file.Name, file => new List<ArchiveFile> { file },
                FileSystemPathIdentity.Comparer);
            var unpaired = new Dictionary<string, List<ArchiveFile>>(FileSystemPathIdentity.Comparer);
            foreach (var file in files.Where(file => IsPart(file.Name)))
            {
                var stem = GogArchiveImportNames.PartStem(file.Name);
                var exact = Path.GetFileNameWithoutExtension(file.Name);
                var possible = primary.Where(candidate =>
                    FileSystemPathIdentity.Equals(Path.GetFileNameWithoutExtension(candidate.Name), exact)).Take(2).ToArray();
                if (possible.Length == 0)
                    possible = primary.Where(candidate =>
                        FileSystemPathIdentity.Equals(Path.GetFileNameWithoutExtension(candidate.Name), stem)).Take(2).ToArray();
                if (possible.Length == 0)
                {
                    var providerNames = directory.Candidates.Where(item =>
                        item.Variant.Files.Any(part => FileSystemPathIdentity.Equals(part.Name, file.Name) &&
                            MatchesImportSize(part.Size, file.Size, HasProviderNameContext(directory, item.Product))))
                        .SelectMany(item => item.Variant.Files).Select(part => part.Name).OfType<string>()
                        .ToHashSet(FileSystemPathIdentity.Comparer);
                    possible = primary.Where(candidate => providerNames.Contains(candidate.Name)).Take(2).ToArray();
                }
                if (possible.Length == 1 && !selected.Contains(file.Name))
                {
                    groups[possible[0].Name].Add(file);
                    continue;
                }
                if (primary.Length != 0 && !IsRecognizable(file))
                    continue;
                if (!unpaired.TryGetValue(stem, out var parts))
                    unpaired.Add(stem, parts = []);
                parts.Add(file);
            }
            foreach (var parts in unpaired.Values)
                groups.Add(parts[0].Name, parts);

            if (groups.Count == 0)
            {
                if (directory.Skipped.Any(LooksLikeInstaller) || directory.ImportMarkers.Count > 0 ||
                    directory.ImportReceipts.Count > 0 && !directory.ImportReceiptsCoveredByManagedInstallers)
                    yield return (directory, null, false, true, false);
            }

            var shared = groups.Count > 1;
            foreach (var (name, members) in groups)
            {
                var folder = new Folder(directory.RelativePath, directory.Directory);
                foreach (var file in members)
                {
                    folder.Files.Add(file.Name, file);
                    if (directory.ImportFileHints.TryGetValue(file.Name, out var hint))
                    {
                        if (hint.Products.Count > 0)
                            folder.ImportNameHints.Add(hint.Products);
                        if (hint.ExactProducts != null)
                            folder.ImportExactNames.UnionWith(hint.ExactProducts);
                        if (hint.StrongProduct != null)
                            folder.ImportStrongNames.Add(hint.StrongProduct);
                        folder.ImportUnmatchedInstallerTitles.UnionWith(hint.UnmatchedStems);
                    }
                    if (directory.ImportReceiptFiles.TryGetValue(file.Name, out var receipts))
                        folder.ImportReceipts.UnionWith(receipts);
                }

                if (!shared)
                {
                    folder.ImportMarkers.UnionWith(directory.ImportMarkers);
                    folder.ImportReceipts.UnionWith(directory.ImportReceipts);
                }
                folder.Candidates.AddRange(directory.Candidates.Where(candidate =>
                    candidate.Variant.Files.Any(part => part.Name != null && folder.Files.ContainsKey(part.Name))));
                yield return (folder, new(new(directory.RelativePath, name),
                    members.Select(file => file.Name).ToArray(), members[0].Identity), shared,
                    !shared || primary.Length == 1 && !IsPart(name), false);
            }
            if (includeAdditionalExecutables)
                foreach (var file in additional)
                    yield return (directory, new(new(directory.RelativePath, file.Name), [file.Name], file.Identity), true, false, true);

            bool IsRecognizable(ArchiveFile file) => selected.Contains(file.Name) ||
                directory.ImportFileHints.ContainsKey(file.Name) || directory.ImportReceiptFiles.ContainsKey(file.Name) ||
                file.Name.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) || file.Name.EndsWith(".run", StringComparison.OrdinalIgnoreCase) ||
                file.Name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
                file.Name.StartsWith("gog_", StringComparison.OrdinalIgnoreCase) ||
                file.Name.StartsWith("patch_", StringComparison.OrdinalIgnoreCase) ||
                file.Name.StartsWith("installer", StringComparison.OrdinalIgnoreCase) ||
                file.Name.StartsWith("gog-", StringComparison.OrdinalIgnoreCase) ||
                directory.Candidates.Any(candidate => candidate.Variant.Files.Any(part => FileSystemPathIdentity.Equals(part.Name, file.Name)));
        }

        private static bool IsPart(string name) => Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase);

    }
}
