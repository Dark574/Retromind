using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using System.Linq;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private sealed record HistoricalOriginalClosure(GogOriginalKey Key, string[] Files, EntryIdentity Directory,
        bool ReleaseBinding);

    // A package can be the last carrier of a completed original removal. Plan
    // the closure while that carrier (or the existing removal journal) is still
    // authoritative. A failed proof leaves the carrier protected.
    private static HistoricalOriginalClosure[]? PlanHistoricalOriginalClosure(Archive archive, GogArchiveOverview overview,
        GogArchivePackageReceipt owner, IReadOnlyDictionary<GogOriginalKey, GogOriginalDecision> decisions,
        Func<ArchivePackageKey, ArchiveUse> usage)
    {
        var links = owner.OriginalPublications().SelectMany(p => p.Originals).ToArray();
        var history = owner.RemovalHistory?.Originals ?? [];
        if (links.Length == 0 && history.IsEmpty) return [];
        var product = owner.Assignment.ProductId;
        var assignment = overview.Manifest.Assignments.Single(a => a.ProductId == product);
        var result = new List<HistoricalOriginalClosure>();
        var candidates = links.Where(link => link.Progress != null && !IsPreflightOnly(link.Progress) || link.Generation != null &&
            overview.Receipts.Any(r => r.GenerationId == link.Generation && r.IsFullyRemoved))
            .Select(link => link.Installer).Concat(history.Select(o => o.Installer)).Distinct();
        foreach (var original in candidates)
        {
            var key = new GogOriginalKey(product, original);
            var decision = decisions.GetValueOrDefault(key);
            var bound = assignment.BoundInstallers.Contains(original);
            var ownedLinks = links.Where(link => link.Installer == original).ToArray();
            var registered = ownedLinks.Select(link => link.Generation).Distinct().ToArray();
            if (registered.Length > 1 || decision is { DirectPlans.IsDefaultOrEmpty: false }) return null;
            var generation = registered.SingleOrDefault();
            var previous = generation == null ? null : overview.Receipts.SingleOrDefault(r => r.GenerationId == generation);
            if (generation != null && (previous == null || !CompletedRemoval(previous))) return null;

            var names = ownedLinks.Select(link => CompletedOriginalFiles(link, previous, decision))
                .Concat(history.Where(o => o.Installer == original).Select(o => o.IsComplete &&
                    o.UncertainFiles.IsDefaultOrEmpty ? o.Files.ToArray() : null));
            if (CompletedOriginalNames(key, names) is not { } files) return null;

            if (decision is { Kind: GogOriginalDecisionKind.Approved or GogOriginalDecisionKind.Consumed } &&
                (ownedLinks.Length == 0 && decision.Kind == GogOriginalDecisionKind.Approved ||
                    ownedLinks.Any(link => link.Revision != decision.Revision || link.Generation != decision.Generation) ||
                    !MatchesCompletedOriginalDecision(decision, files)))
                return null;

            // Other claims must agree with the completed evidence. Never remove
            // the registration of an active or independently owned package.
            foreach (var peer in overview.Receipts.Where(r => r.GenerationId != owner.GenerationId))
            {
                var sameProduct = peer.Assignment.ProductId == product;
                var claims = peer.OriginalPublications().SelectMany(p => p.Originals)
                    .Where(link => link.Installer == original).ToArray();
                if (claims.Length > 0 && (!sameProduct ||
                    usage(new(DownloadStore.Gog, archive.Id, product, peer.GenerationId, peer.PackageRevision)) != ArchiveUse.None ||
                     claims.Any(link => link.Progress != null &&
                        (CompletedOriginalFiles(link, previous, decision) is not { } completed ||
                         !files.ToHashSet(StringComparer.Ordinal).SetEquals(completed)) ||
                        decision is { Kind: GogOriginalDecisionKind.Approved or GogOriginalDecisionKind.Consumed } &&
                        (link.Revision != decision.Revision || link.Generation != decision.Generation))))
                    return null;
                if (peer.SourceDirectory.Equals(original.Directory, StringComparison.OrdinalIgnoreCase) &&
                    peer.Files.Any(f => files.Contains(f.RelativePath, StringComparer.OrdinalIgnoreCase)) &&
                    (peer.GenerationId != generation || !peer.IsFullyRemoved)) return null;
                if (peer.RemovalHistory?.Originals.Any(o => o.Installer == original &&
                    (!o.IsComplete || !files.ToHashSet(StringComparer.Ordinal).SetEquals(o.Files))) == true)
                    return null;
            }
            if (decisions.Values.Any(d => d.Key != key && d.Key.Installer.Directory.Equals(original.Directory, StringComparison.OrdinalIgnoreCase) &&
                    (d.Kind == GogOriginalDecisionKind.Approved || !d.DirectPlans.IsDefaultOrEmpty) &&
                    (files.Contains(d.Key.Installer.FileName, StringComparer.OrdinalIgnoreCase) ||
                        d.LocalParts.Any(p => files.Contains(p.Name, StringComparer.OrdinalIgnoreCase)))) ||
                overview.Manifest.Assignments.Any(a => a.ProductId != product && a.BoundInstallers.Any(r =>
                    r.Directory.Equals(original.Directory, StringComparison.OrdinalIgnoreCase) &&
                    files.Contains(r.FileName, StringComparer.OrdinalIgnoreCase))) ||
                HasRelevantCleanupIssue(overview, original.Directory, assignment.RelativePath))
                return null;
            // A registered predecessor retains its own durable receipt. Its
            // explicit binding is retired by the common completed-removal path.
            if (archive.FindDirectory(original.Directory) is not { } directory ||
                !HistoricalFilesAbsent(archive, original, files, directory) ||
                !HistoricalOwnersCurrent(archive, overview, original)) return null;
            result.Add(new(key, files, directory, bound && previous == null));
        }
        return result.ToArray();
    }

    private static bool HistoricalOwnersCurrent(Archive archive, GogArchiveOverview overview, GogArchiveInstallerReference original) =>
        MatchesOriginalReceiptIndex(archive, overview with { Directories = overview.Directories
            .Where(pair => ContainsDirectory(pair.Key, original.Directory))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) });

    private static bool HistoricalFilesAbsent(Archive archive, GogArchiveInstallerReference original,
        IReadOnlyCollection<string> files, EntryIdentity expected)
    {
        using var source = archive.OpenDirectory(original.Directory);
        if (source == null || source.Identity != expected) return false;
        var stem = Path.GetFileNameWithoutExtension(original.FileName);
        return !source.EnumerateNames().Any(name => files.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            GogArchiveInstallerParts.IsWindowsEntry(original.FileName) && Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase) &&
            (stem.Equals(Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase) ||
             stem.Equals(GogArchiveImportNames.PartStem(name), StringComparison.OrdinalIgnoreCase)));
    }

    private GogArchiveManifest FinishHistoricalOriginalClosure(Archive archive, GogArchiveManifest manifest,
        GogArchiveOverview overview, GogArchivePackageReceipt owner, HistoricalOriginalClosure[] closures, Action verify)
    {
        if (closures.Length == 0) return manifest;
        var product = owner.Assignment.ProductId;
        var decisions = ReadDecisions(archive, out var stamp, out var authority);
        if (closures.Any(c => decisions.GetValueOrDefault(c.Key)?.Kind == GogOriginalDecisionKind.Consumed) &&
            ResynchronizeRetiredDecision(archive, product, stamp, authority, Verify))
            decisions = ReadDecisions(archive, out stamp, out authority);

        var changes = closures.Where(c => decisions.GetValueOrDefault(c.Key)?.Kind == GogOriginalDecisionKind.Approved).ToArray();
        if (decisions.Values.Any(d => d.AuthorityProtected)) throw new CleanupStateException();
        if (changes.Length != 0 || authority == null &&
            closures.Any(c => decisions.GetValueOrDefault(c.Key)?.Kind == GogOriginalDecisionKind.Consumed))
        {
            foreach (var closure in changes)
                decisions[closure.Key] = ConsumeOriginalDecision(decisions[closure.Key], closure.Files);
            WriteDecisions(archive, decisions, stamp, Verify, establishAuthority: true);
            stamp = archive.Directory.ObserveFile(OriginalsFile);
            authority = archive.Directory.ObserveFile(OriginalAuthorityFile);
        }
        ConfirmOriginalDecisionStorage(archive, stamp, authority);
        Verify();
        var released = closures.Where(c => c.ReleaseBinding).Select(c => c.Key.Installer).ToArray();
        var next = released.Length == 0 ? manifest : ReleaseBindings(manifest, product, released);
        if (Validate(null, next) != GogArchiveManifestStatus.Ready) throw new CleanupStateException();
        return next;

        void Verify()
        {
            verify();
            if (closures.Any(c => !HistoricalFilesAbsent(archive, c.Key.Installer, c.Files, c.Directory) ||
                !HistoricalOwnersCurrent(archive, overview, c.Key.Installer)))
                throw new CleanupStateException();
        }
    }

}
