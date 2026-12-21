using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveLocalDisplay(GogArchiveLocalHistory History, GogArchiveLocalFinding[] Findings);

internal sealed partial class GogArchiveManifestStore
{
    private static readonly Lazy<string?> ArchiveCheckBoot = new(() =>
    {
        try
        {
            return Guid.TryParse(File.ReadAllText("/proc/sys/kernel/random/boot_id"), out var boot) ? boot.ToString("N") : null;
        }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    });

    internal static string CheckReceiptKey(GogArchivePackageReceipt receipt) => CheckKey(new
    {
        receipt.GenerationId, receipt.Assignment.ProductId, receipt.Assignment.BaseProductId,
        receipt.SourceDirectory, receipt.SourceIdentity, receipt.Files, PartsRemoved = receipt.RemovedPartIndices.Order().ToArray()
    });

    internal static string CheckKey<T>(T value) => GogArchiveImportCheckpoint.Hash(JsonSerializer.Serialize(value));

    private static GogArchiveCheckBinding ObserveCheckBinding(Archive archive) =>
        new(archive.Id, archive.Directory.Identity, archive.Directory.ReadUniqueMountId(),
            ArchiveCheckBoot.Value, archive.Directory.ReadExtFileSystemBinding());

    // Confirm prior concrete findings before presenting them. Managed stock is assessed
    // from the current overview and presence information, independently of scan history.
    internal Task<GogArchiveLocalDisplay?> ReadLocalCheckDisplayAsync(DownloadSettings selection, GogArchiveOverview overview,
        GogArchivePresence presence, GogArchiveLocalHistory? history, CancellationToken ct) => Task.Run<GogArchiveLocalDisplay?>(() =>
    {
        if (history == null)
            return null;
        var observed = history.Observation;
        if (observed is not { Binding: not null, Directories: not null, Findings: { Length: > 0 } } ||
            overview.CheckBinding is not { } binding || !overview.CanCompare || !binding.Continues(observed.Binding))
            return new(history, []);

        var findings = new List<GogArchiveLocalFinding>();
        var findingGroups = observed.Findings.ToLookup(FindingDirectory, StringComparer.Ordinal);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var scope = new LocalCheckScope(overview);
        var receiptParts = presence.DocumentedSets.Where(set => set.CheckedParts != null && findingGroups.Contains(set.Directory))
            .SelectMany(set => set.CheckedParts!.Select(part => (set.Directory, part.Key, part.Value)))
            .GroupBy(entry => (entry.Directory, entry.Key))
            .Where(group => group.Select(entry => entry.Value).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Value);
        try
        {
            using var archive = Open(selection);
            if (archive.Directory.Identity != binding.Directory ||
                (binding.Mount is { } mount && archive.Directory.ReadUniqueMountId() != mount))
                return new(history, []);
            foreach (var group in findingGroups)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsRelativeDirectory(group.Key))
                    continue;
                if (observed.Directories.TryGetValue(group.Key, out var previous) && DirectoryMatches(group.Key, previous))
                    findings.AddRange(group);
                else
                    changed.Add(group.Key);
            }
            archive.Verify();

            bool DirectoryMatches(string path, GogArchiveLocalDirectory previous)
            {
                var storedBinding = previous.Binding ?? observed.Binding;
                if (previous.Scope != scope.Key(path) || !binding.Continues(storedBinding))
                    return false;
                bool Matches(FileStamp? actual, FileStamp? stored) => binding.Matches(actual, stored, storedBinding);
                try
                {
                    if (overview.Directories.TryGetValue(path, out var fromOverview) && !Matches(fromOverview.Stamp, previous.Stamp))
                        return false;
                    if (fromOverview != null &&
                        previous.Files.All(file => receiptParts.TryGetValue((path, file.Key), out var stamp) &&
                            Matches(stamp, file.Value)))
                        return true;
                    using var directory = archive.OpenDirectory(path);
                    if (!Matches(directory?.ObserveDirectory(), previous.Stamp))
                        return false;
                    return previous.Files.All(file => IsReceiptPart(file.Key) &&
                        Matches(receiptParts.TryGetValue((path, file.Key), out var stamp) ? stamp : directory?.ObserveFile(file.Key), file.Value));
                }
                catch (Exception ex) when (IsFileError(ex)) { return false; }
            }
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return new(history, []);
        }
        // A changed scope with a known finding needs a fresh assessment of that
        // scope only. Clean historical scopes never cause another scan.
        if (changed.Count != 0)
        {
            var fresh = CheckLocalInventory(selection, ct, captureObservation: true, progress: null, changed, held: null);
            if (fresh.Status is GogArchiveLocalStatus.Complete or GogArchiveLocalStatus.Partial &&
                fresh.Overview?.ManifestStamp == overview.ManifestStamp && fresh.Overview?.CheckBinding == binding)
            {
                findings.AddRange(fresh.Findings.Where(finding => changed.Any(path =>
                    ContainsDirectory(path, FindingDirectory(finding)) && (path != "." || FindingDirectory(finding) == "."))));
            }
        }
        return new(history, findings.DistinctBy(finding => (finding.Kind, finding.Path, finding.Assignment?.ProductId)).ToArray());
    }, ct);

    private static string Parent(string path) => Path.GetDirectoryName(path) is { Length: > 0 } dir ? dir : ".";

    internal static string FindingDirectory(GogArchiveLocalFinding finding) =>
        finding.ScopeDirectory ?? (finding.Kind is GogArchiveLocalFindingKind.MissingDirectory or GogArchiveLocalFindingKind.UnassignedDirectory or
            GogArchiveLocalFindingKind.PublicationPending ? finding.Path : Parent(finding.Path));

    private sealed class LocalCheckScope(GogArchiveOverview overview)
    {
        private readonly ILookup<string, GogArchiveAssignment> _folders = overview.Manifest.Assignments
            .ToLookup(item => item.RelativePath, StringComparer.Ordinal);
        private readonly ILookup<string, (GogArchiveInstallerReference Reference, GogArchiveAssignment Assignment)> _explicit =
            overview.Manifest.Assignments.SelectMany(item => item.BoundInstallers.Select(reference => (reference, item)))
                .ToLookup(entry => entry.reference.Directory, StringComparer.Ordinal);
        private readonly ILookup<string, GogArchivePackageReceipt> _receipts = overview.Receipts
            .ToLookup(receipt => receipt.SourceDirectory, StringComparer.Ordinal);
        private readonly ILookup<string, string> _ignored = EffectiveIgnoredImportFiles(overview.Manifest.Document, overview.Receipts);

        private readonly ILookup<string, string> _pending = overview.Issues.Where(issue => issue.Pending != null)
            .SelectMany(issue => new[] { issue.Pending!.SourceDirectory, issue.Pending.Assignment.RelativePath }
                .Distinct(StringComparer.Ordinal).Select(path => (path, issue.Pending.GenerationId)))
            .ToLookup(item => item.path, item => item.GenerationId, StringComparer.Ordinal);

        internal string Key(string path) => _pending.Contains(path)
            ? CheckKey(_pending[path].Order(StringComparer.Ordinal).ToArray())
            : CheckKey(new
        {
            Assignments = Relevant(path).Select(item => new { item.ProductId, item.BaseProductId, item.RelativePath, item.HasDirectoryScope })
                .Distinct().OrderBy(item => item.ProductId, StringComparer.Ordinal).ToArray(),
            Explicit = _explicit[path].Select(item => (item.Assignment.ProductId, item.Reference.FileName))
                .OrderBy(item => item.ProductId, StringComparer.Ordinal).ThenBy(item => item.FileName, StringComparer.Ordinal)
                .Select(item => new { item.ProductId, item.FileName }).ToArray(),
            Receipts = _receipts[path].Select(CheckReceiptKey).Order(StringComparer.Ordinal).ToArray(),
            Ignored = _ignored[path].Order(StringComparer.Ordinal).ToArray()
        });

        private IEnumerable<GogArchiveAssignment> Relevant(string path)
        {
            foreach (var assignment in _folders[path])
                yield return assignment;
            foreach (var item in _explicit[path])
                yield return item.Assignment;
            for (var folder = path; folder != ".";)
            {
                folder = Parent(folder);
                var parents = _folders[folder].Where(item => item.HasDirectoryScope).ToArray();
                if (parents.Length == 0)
                    continue;
                foreach (var parent in parents)
                    yield return parent;
                yield break;
            }
        }
    }
}
