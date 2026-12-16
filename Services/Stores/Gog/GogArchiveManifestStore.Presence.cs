using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchivePresenceState { Missing, Unknown, Incomplete, Complete, Unassessable }

internal sealed record GogArchiveInstallerPresence(string ProductId, string Directory, string? File,
    GogArchivePresenceState State, GogInstallPlatform? Platform = null, string? Language = null, string? Version = null,
    IReadOnlyList<string>? MissingParts = null, GogArchivePackageReceipt? Receipt = null)
{
    internal IReadOnlyList<GogOriginalProtectionReason> ReceiptProtection { get; init; } = [];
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
    // Display evidence only. Reuse the assigned-directory and original-set observations already made
    // for the overview. Managed generations need only statx on paths named in their own receipt.
    private static GogArchivePresence ReadInstallerPresence(Archive archive, GogArchiveOverview overview,
        IReadOnlyList<GogOriginalSet> originals, IReadOnlySet<GogOriginalKey> removedOriginals,
        IReadOnlySet<string> removedGenerations, bool canRebind, CancellationToken ct)
    {
        var result = new List<GogArchiveInstallerPresence>();
        var receipts = overview.Receipts.ToLookup(receipt => receipt.SourceDirectory, StringComparer.Ordinal);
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

        foreach (var original in originals.Where(set => set.Generation == null && !removedOriginals.Contains(set.Key) &&
            set.Protection?.Kind is not (GogOriginalProtection.MissingBinding or GogOriginalProtection.AuxiliaryInstaller)))
        {
            ct.ThrowIfCancellationRequested();
            var reference = original.Key.Installer;
            var names = original.Parts.Select(part => part.Name).ToArray();
            var primary = original.Parts.FirstOrDefault(part => part.Name == reference.FileName);
            var guess = original.Protection?.Kind;
            var state = guess switch
            {
                GogOriginalProtection.MissingDirectory => GogArchivePresenceState.Missing,
                GogOriginalProtection.IncompleteSet when primary != null => GogArchivePresenceState.Incomplete,
                null when original.Parts.All(part => ReadableMode(part.Stamp)) => GogArchivePresenceState.Unknown,
                _ => GogArchivePresenceState.Unassessable
            };
            // A historical observation can flag missing files when the same entry point
            // survives. It never proves that the original set had no further parts.
            var previous = original.Decision is { Generation: null } decision && primary != null &&
                decision.LocalParts.Any(part => part.Name == primary.Name && part.RecordedStamp.MatchesLocalObservation(primary.Stamp))
                ? decision.LocalParts.Where(part => !names.Contains(part.Name, StringComparer.Ordinal)).Select(part => part.Name).ToArray()
                : [];
            var missing = state == GogArchivePresenceState.Unknown ? previous : [];
            if (guess == GogOriginalProtection.IncompleteSet && primary == null)
            {
                try
                {
                    using var directory = archive.OpenDirectory(reference.Directory);
                    if (directory?.ObserveFile(reference.FileName) == null)
                    {
                        state = GogArchivePresenceState.Missing;
                        missing = [reference.FileName];
                    }
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { }
            }
            if (state == GogArchivePresenceState.Incomplete &&
                GogArchiveInstallerParts.FirstMissingNumber(reference.FileName, names) is { } first)
                missing = [first];
            result.Add(new(original.Key.ProductId, reference.Directory, reference.FileName, state,
                original.Platform, original.ProvenVariant?.Language, original.Version, missing));
        }

        var byProduct = result.Select(set => set.ProductId).ToHashSet(StringComparer.Ordinal);
        var claimed = overview.Receipts.SelectMany(receipt => receipt.Files.Select(file => (receipt.SourceDirectory, file.RelativePath)))
            .Concat(originals.SelectMany(set => set.Parts.Select(part => (set.Key.Installer.Directory, part.Name))))
            .ToHashSet(new CleanupPathComparer());
        var ignored = EffectiveIgnoredImportFiles(overview.Manifest.Document, overview.Receipts);
        foreach (var assignment in overview.Manifest.Assignments.Where(assignment => !byProduct.Contains(assignment.ProductId)))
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
            var protection = new List<GogOriginalProtectionReason>();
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
}
