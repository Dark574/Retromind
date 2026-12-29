using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Services.Stores.Gog.GogArchiveCleanupRules;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchivePresenceIssueKind { ChangedFile, ChangedDirectory, MissingRecordedMode, MissingRecordedDirectory, UnconfirmedMount, IncompleteSet, UnsafeFile }
internal sealed record GogArchivePresenceIssue(GogArchivePresenceIssueKind Kind, string? File = null);

internal enum GogArchivePresenceState { Missing, Unknown, Incomplete, Complete, Unassessable }

internal sealed record GogArchiveInstallerPresence(string ProductId, string Directory, string? File,
    GogArchivePresenceState State, GogInstallPlatform? Platform = null, string? Language = null, string? Version = null,
    IReadOnlyList<string>? MissingParts = null, GogArchivePackageReceipt? Receipt = null)
{
    internal IReadOnlyList<GogArchivePresenceIssue> ReceiptProtection { get; init; } = [];
    internal IReadOnlyDictionary<string, LinuxFileSystemHelper.FileStamp?>? CheckedParts { get; init; }
    internal LinuxFileSystemHelper.EntryIdentity? CheckedDirectory { get; init; }
}

internal sealed class GogArchivePresence(GogArchiveOverview? overview, IEnumerable<GogArchiveInstallerPresence> sets)
{
    internal static readonly GogArchivePresence Unavailable = new(null, []);
    private readonly ILookup<string, GogArchiveInstallerPresence> _sets = sets.ToLookup(set => set.ProductId, StringComparer.Ordinal);

    internal IEnumerable<GogArchiveInstallerPresence> this[string product] => _sets[product];
    internal bool Available => overview != null;
    internal bool Matches(GogArchiveOverview current) => overview?.Manifest is { } manifest &&
        manifest.ArchiveId == current.Manifest.ArchiveId && manifest.DirectoryIdentity == current.Manifest.DirectoryIdentity;
    internal bool AllComplete(string product) => _sets.Contains(product) &&
        _sets[product].All(set => set.State == GogArchivePresenceState.Complete);
    internal IEnumerable<GogArchiveInstallerPresence> DocumentedSets => _sets.SelectMany(group => group)
        .Where(set => set.Receipt != null);

    internal bool HasCompleteOffer(GogArchiveUpdatePlan plan)
    {
        var offer = plan.Offer;
        return _sets[plan.ProductId].Any(set => set is { State: GogArchivePresenceState.Complete, Receipt: { } receipt } &&
            receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.Assignment.BaseProductId == plan.BaseProductId &&
            receipt.Platform == offer.Platform && receipt.Language == offer.Language && receipt.GroupId == offer.GroupId &&
            receipt.VersionLabel == offer.VersionLabel && receipt.Files.Length == offer.Files.Length &&
            offer.Files.All(part => receipt.Files.Any(file => file.RelativePath == part.Name && file.Size == part.Size &&
                string.Equals(file.ProviderMd5, part.Md5, StringComparison.OrdinalIgnoreCase))));
    }
}

internal sealed partial class GogArchiveManifestStore
{
    internal GogArchivePresence ReadSelectedPresence(Models.DownloadSettings settings, GogArchiveOverview overview,
        IReadOnlySet<string> products, CancellationToken ct)
    {
        using var archive = Open(settings);
        if (!MatchesOverview(archive, overview, ct)) return GogArchivePresence.Unavailable;
        return ReadInstallerPresence(archive, overview, new HashSet<string>(), false, ct, products);
    }

    // Display evidence only. Reuse the assigned-directory and original-set observations already made
    // for the overview. Managed generations need only statx on paths named in their own receipt.
    private static GogArchivePresence ReadInstallerPresence(Archive archive, GogArchiveOverview overview,
        IReadOnlySet<string> removedGenerations, bool canRebind, CancellationToken ct, IReadOnlySet<string>? products = null)
    {
        var result = new List<GogArchiveInstallerPresence>();
        var receipts = overview.Receipts.Where(receipt => products == null || products.Contains(receipt.Assignment.ProductId))
            .ToLookup(receipt => receipt.SourceDirectory, StringComparer.Ordinal);
        foreach (var group in receipts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var source = archive.OpenDirectory(group.Key);
                var before = source?.ObserveDirectory();
                var start = result.Count;
                foreach (var receipt in group.Where(receipt => !removedGenerations.Contains(receipt.GenerationId)))
                    result.Add(ObserveReceipt(receipt, source));
                if (before != source?.ObserveDirectory())
                    for (var index = start; index < result.Count; index++)
                        result[index] = result[index] with
                        {
                            State = GogArchivePresenceState.Unassessable, MissingParts = null, ReceiptProtection = [],
                            CheckedParts = null, CheckedDirectory = null
                        };
            }
            catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
            {
                // Path access can fail before or after a partial observation. Report each affected
                // generation once without using the partial observation as evidence of absence.
                result.RemoveAll(set => set.Receipt != null && set.Directory == group.Key);
                result.AddRange(group.Where(receipt => !removedGenerations.Contains(receipt.GenerationId))
                    .Select(receipt => FromReceipt(receipt, GogArchivePresenceState.Unassessable)));
            }
        }

        var claimed = overview.Receipts.SelectMany(receipt => receipt.Files.Select(file => (receipt.SourceDirectory, file.RelativePath)))
            .ToHashSet(new CleanupPathComparer());
        foreach (var assignment in overview.Manifest.Assignments.Where(assignment => products == null || products.Contains(assignment.ProductId)))
        {
            var references = assignment.BoundInstallers.Where(r => IsInstallerEntry(r.FileName));
            foreach (var reference in references.Distinct().Where(r => !claimed.Contains((r.Directory, r.FileName))))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var source = archive.OpenDirectory(reference.Directory);
                    var stamp = source?.ObserveFile(reference.FileName);
                    var names = source == null ? [] : ReadExplicitInstallerFiles(source, reference);
                    var parts = names.ToDictionary(n => n, n => source!.ObserveFile(n), StringComparer.Ordinal);
                    var missing = GogArchiveInstallerParts.FirstMissingNumber(reference.FileName, names);
                    var state = stamp == null ? GogArchivePresenceState.Missing : names.Count == 0 || !ReadableMode(stamp.Value)
                        ? GogArchivePresenceState.Unassessable : missing != null ? GogArchivePresenceState.Incomplete : GogArchivePresenceState.Unknown;
                    result.Add(new(assignment.ProductId, reference.Directory, reference.FileName, state,
                        GogArchiveInstallerParts.IsWindowsEntry(reference.FileName) ? GogInstallPlatform.Windows : GogInstallPlatform.Linux,
                        Version: GogArchiveImportNames.ReadImportName(reference.FileName, assignment.ProductTitle).DisplayVersion,
                        MissingParts: stamp == null ? [reference.FileName] : missing == null ? [] : [missing]) { CheckedParts = parts, CheckedDirectory = source?.Identity });
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                { result.Add(new(assignment.ProductId, reference.Directory, reference.FileName, GogArchivePresenceState.Unassessable)); }
            }
        }
        var byProduct = result.Select(set => set.ProductId).ToHashSet(StringComparer.Ordinal);
        var ignored = EffectiveIgnoredImportFiles(overview.Manifest.Document, overview.Receipts);
        foreach (var assignment in overview.Manifest.Assignments.Where(assignment => !byProduct.Contains(assignment.ProductId) &&
            (products == null || products.Contains(assignment.ProductId))))
        {
            ct.ThrowIfCancellationRequested();
            var directory = assignment.RelativePath;
            var names = overview.Directories[directory].InstallerNames ?? [];
            var unassigned = names.Any(name => !claimed.Contains((directory, name)) &&
                !ignored[directory].Contains(name, FileSystemPathIdentity.Comparer));
            var state = unassigned || HasPresenceIssue(directory, directory) ||
                overview.Issues.Any(issue => issue.Pending?.Assignment.ProductId == assignment.ProductId)
                ? GogArchivePresenceState.Unassessable : GogArchivePresenceState.Missing;
            result.Add(new(assignment.ProductId, directory, null, state));
        }
        return new(overview, result);

        GogArchiveInstallerPresence ObserveReceipt(GogArchivePackageReceipt receipt, LinuxFileSystemHelper.DirectoryHandle? source)
        {
            var missing = new List<string>();
            var protection = new List<GogArchivePresenceIssue>();
            var observed = new Dictionary<string, LinuxFileSystemHelper.FileStamp?>(StringComparer.Ordinal);
            var different = false;
            var unsafeFile = HasPresenceIssue(receipt.SourceDirectory, receipt.Assignment.RelativePath) ||
                receipt.IsFullyRemoved ||
                source != null && receipt.SourceIdentity is { } expected &&
                !GogArchiveRecordedFileStamp.SameLocalIdentity(expected, source.Identity);
            if (source != null && ReceiptDirectoryProtection(receipt.SourceIdentity, source.Identity, canRebind) is { } directoryProtection)
                protection.Add(new(directoryProtection));
            foreach (var part in receipt.Files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var stamp = source?.ObserveFile(part.RelativePath);
                    observed.Add(part.RelativePath, stamp);
                    if (stamp is not { } actual)
                        missing.Add(part.RelativePath);
                    else
                    {
                        RecordReceiptFileProtection(part, actual, canRebind, (kind, file) => protection.Add(new(kind, file)));
                        if (!ReadableMode(actual))
                            unsafeFile = true;
                        else if (actual.Size != part.Size)
                            different = true;
                        else if (!part.RecordedFileIdentity.MatchesLocalObservation(actual))
                            unsafeFile = true;
                    }
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                { unsafeFile = true; }
            }
            return FromReceipt(receipt, unsafeFile ? GogArchivePresenceState.Unassessable :
                missing.Count == receipt.Files.Length ? GogArchivePresenceState.Missing :
                missing.Count != 0 || different ? GogArchivePresenceState.Incomplete :
                receipt.HasRemoval ? GogArchivePresenceState.Unassessable : GogArchivePresenceState.Complete, missing)
                with { ReceiptProtection = protection, CheckedParts = observed, CheckedDirectory = source?.Identity };
        }

        bool HasPresenceIssue(string source, string assigned) => overview.Issues.Any(issue =>
        {
            if (issue.Problem is GogArchiveReceiptProblem.MissingDirectory or GogArchiveReceiptProblem.PublicationPending) return false;
            var path = Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } parent ? parent : ".";
            return Overlaps(path, source) || Overlaps(path, assigned);
        });
    }

    private static bool ReadableMode(LinuxFileSystemHelper.FileStamp stamp) =>
        (stamp.Mode & (UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead)) != 0;

    private static GogArchiveInstallerPresence FromReceipt(GogArchivePackageReceipt receipt, GogArchivePresenceState state,
        IReadOnlyList<string>? missing = null) =>
        new(receipt.Assignment.ProductId, receipt.SourceDirectory,
            receipt.Files.FirstOrDefault(part => IsInstallerEntry(part.RelativePath))?.RelativePath,
            state, receipt.Platform, receipt.Language, receipt.VersionLabel, missing, receipt);
    private static GogArchivePresenceIssueKind? ReceiptDirectoryProtection(LinuxFileSystemHelper.EntryIdentity? recorded,
        LinuxFileSystemHelper.EntryIdentity actual, bool canRebind)
    {
        if (recorded is not { } expected)
            return GogArchivePresenceIssueKind.MissingRecordedDirectory;
        if (SameCleanupEntry(expected, actual, canRebind))
            return null;
        return GogArchiveRecordedFileStamp.SameLocalIdentity(expected, actual)
            ? GogArchivePresenceIssueKind.UnconfirmedMount : GogArchivePresenceIssueKind.ChangedDirectory;
    }

    private static void RecordReceiptFileProtection(GogArchiveReceiptPart part, LinuxFileSystemHelper.FileStamp actual,
        bool canRebind, Action<GogArchivePresenceIssueKind, string?> protect)
    {
        var expected = part.FileIdentity;
        var hasMode = part.RecordedFileIdentity.HasMode;
        if (hasMode && SameCleanupStamp(expected, actual, canRebind))
            return;

        // Classify a mount change independently of the remaining historical fields.
        var mountDiffers = !canRebind && expected.Identity.MountId != actual.Identity.MountId;
        if (!part.RecordedFileIdentity.Evidence.Matches(actual,
                canRebind ? ArchiveBinding.ConfirmedFileSystem : ArchiveBinding.Remounted))
            protect(GogArchivePresenceIssueKind.ChangedFile, part.RelativePath);
        if (mountDiffers)
            protect(GogArchivePresenceIssueKind.UnconfirmedMount, null);
        if (!hasMode)
            protect(GogArchivePresenceIssueKind.MissingRecordedMode, part.RelativePath);
    }


}
