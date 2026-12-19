using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal const string OriginalsFile = ".retromind-gog-original-decisions-v1.json";
    internal const string OriginalAuthorityFile = ".retromind-gog-original-authority-v1.json";
    private const int MaxOriginalBytes = 16 * 1024 * 1024;

    // A revocation can ask the in-process cleanup reader to release the archive lease.
    // The durable decisions and any authority snapshot must still agree.
    private sealed class OriginalCleanupInterruption { internal volatile bool Requested; }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, OriginalCleanupInterruption> ActiveOriginalCleanup = new();

    private async Task<FileStream> AcquireDecisionLeaseAsync(Archive archive, bool withdrawing, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (archive.TryExistingLease(true, out var exists) is { } lease) return lease;
            if (!exists || !withdrawing || clock.Elapsed >= TimeSpan.FromSeconds(5)) throw new IOException("Archive busy.");
            if (ActiveOriginalCleanup.TryGetValue(archive.Id, out var run))
            {
                run.Requested = true;
                checkpoint?.Invoke(GogArchiveManifestCheckpoint.OriginalWithdrawalRequested, OriginalsFile);
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private static string DecisionHash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions)));

    private static bool SameDecision(GogOriginalDecision? current, GogOriginalDecision? selected) =>
        current == null || selected == null ? current == selected :
            current.Revision == selected.Revision && current.AuthorityProtected == selected.AuthorityProtected &&
            DecisionHash(current with { DirectPlans = default }) == DecisionHash(selected with { DirectPlans = default });

    private static Dictionary<GogOriginalKey, GogOriginalDecision> ReadDecisions(Archive archive,
        out LinuxFileSystemHelper.FileStamp? stamp) => ReadDecisions(archive, out stamp, out _);

    private static Dictionary<GogOriginalKey, GogOriginalDecision> ReadDecisions(Archive archive,
        out LinuxFileSystemHelper.FileStamp? stamp, out LinuxFileSystemHelper.FileStamp? authority)
    {
        var saved = ReadDecisionDocument(archive.Directory, archive.Id, OriginalAuthorityFile, out authority, out var savedChecksum);
        var decisions = ReadDecisionDocument(archive.Directory, archive.Id, OriginalsFile, out stamp, out var checksum);
        return authority == null || checksum == savedChecksum ? decisions : ProtectHistoricalDecisions(decisions, saved);
    }

    private static Dictionary<GogOriginalKey, GogOriginalDecision> ProtectHistoricalDecisions(
        Dictionary<GogOriginalKey, GogOriginalDecision> decisions, Dictionary<GogOriginalKey, GogOriginalDecision> saved)
    {
        foreach (var item in saved.Values)
        {
            if (item.Kind == GogOriginalDecisionKind.Consumed && decisions.GetValueOrDefault(item.Key)?.Kind == GogOriginalDecisionKind.Revoked)
                continue;
            if (item.Kind != GogOriginalDecisionKind.Approved ||
                decisions.GetValueOrDefault(item.Key)?.Kind is not (GogOriginalDecisionKind.Revoked or GogOriginalDecisionKind.Consumed))
                decisions[item.Key] = item;
        }
        foreach (var item in decisions.Values.Where(item => item.Kind == GogOriginalDecisionKind.Approved).ToArray())
            decisions[item.Key] = item with { AuthorityProtected = true, DirectPlans = default };
        return decisions;
    }

    private static Dictionary<GogOriginalKey, GogOriginalDecision> ReadDecisionDocument(
        LinuxFileSystemHelper.DirectoryHandle directory, string archiveId, string name,
        out LinuxFileSystemHelper.FileStamp? stamp, out string? checksum)
    {
        checksum = null;
        stamp = directory.ObserveFile(name);
        if (stamp == null)
            return [];
        var bytes = ReadStableMetadata(directory, name, MaxOriginalBytes, stamp.Value);
        GogOriginalDocument? doc;
        try { doc = JsonSerializer.Deserialize<GogOriginalDocument>(bytes, JsonOptions); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid original installer decisions.", ex); }
        if (doc == null || doc.Schema != 1 || doc.ArchiveId != archiveId || doc.Entries.IsDefault)
            throw new InvalidDataException("Invalid original installer decisions.");
        var result = new Dictionary<GogOriginalKey, GogOriginalDecision>();
        var revisions = new HashSet<Guid>();
        foreach (var item in doc.Entries)
        {
            if (item?.Key?.Installer == null || !GogInstallService.IsArchiveProductId(item.Key.ProductId) ||
                !IsRelativeDirectory(item.Key.Installer.Directory) || !IsReceiptPart(item.Key.Installer.FileName) ||
                item.Revision == Guid.Empty || !revisions.Add(item.Revision) || !Enum.IsDefined(item.Kind) || !IsHex(item.Fingerprint, 64) ||
                !item.DirectPlans.IsDefault && (item.DirectPlans.Contains(Guid.Empty) ||
                    item.DirectPlans.Distinct().Count() != item.DirectPlans.Length) ||
                item.LocalParts.IsDefault || item.Generation != null && !IsHex(item.Generation, 64) ||
                item.Variant is { IsValid: false } ||
                item.LocalParts.Any(p => p == null || !IsReceiptPart(p.Name) || p.Stamp.Size <= 0 ||
                    !p.Stamp.Identity.IsRegularFile || p.Stamp.Identity.Inode == 0 ||
                    p.Stamp.ChangeNanoseconds >= 1_000_000_000 || p.Stamp.WriteNanoseconds >= 1_000_000_000 ||
                    p.Sha256 == null || !IsHex(p.Sha256, 64)) ||
                item.LocalParts.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != item.LocalParts.Length ||
                (item.Kind == GogOriginalDecisionKind.Consumed ?
                    !item.LocalParts.IsEmpty || !item.DirectPlans.IsDefaultOrEmpty || item.CompletedFiles.IsDefaultOrEmpty ||
                    item.CompletedFiles.Any(name => !IsReceiptPart(name)) ||
                    item.CompletedFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != item.CompletedFiles.Length ||
                    !item.CompletedFiles.Contains(item.Key.Installer.FileName, StringComparer.Ordinal) : !item.CompletedFiles.IsDefaultOrEmpty) ||
                item.Kind == GogOriginalDecisionKind.Approved && (item.Variant?.IsValid != true ||
                    item.Generation == null && !item.LocalParts.Any(p => p.Name == item.Key.Installer.FileName)) ||
                !result.TryAdd(item.Key, item))
                throw new InvalidDataException("Invalid original installer entry.");
        }
        // Validate shapes before canonicalizing. A missing immutable array has no serialized representation.
        // The decision-part stamp converter writes only the historical fields actually present.
        if (DecisionHash(new { doc.ArchiveId, doc.Entries }) != doc.Checksum)
            throw new InvalidDataException("Invalid original installer decisions.");
        checksum = doc.Checksum;
        return result;
    }

    internal static GogOriginalScope? CaptureOriginalScope(DownloadSettings settings, Guid operation,
        IReadOnlyCollection<string> products)
    {
        if (!GogArchiveVolume.TryReadConfirmedIdentity(settings, out var id, out _) ||
            settings.CleanupConsentFor(id) == null || products.Count == 0) return null;
        try
        {
            using var archive = Open(settings);
            // Planning only captures identities. A stable read is possible even when cleanup
            // holds the lease. Publication and removal both revalidate under an exclusive lease.
            var manifestStamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            var decisions = ReadDecisions(archive, out var stamp, out var authority);
            var claims = PlannedClaims(archive, settings, products, decisions);
            archive.Verify();
            return !claims.IsEmpty && archive.Directory.ObserveFile(OriginalsFile) == stamp &&
                archive.Directory.ObserveFile(OriginalAuthorityFile) == authority &&
                archive.Directory.ObserveFile(GogArchiveManifest.FileName) == manifestStamp ? new(operation, claims) : null;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { return null; }
    }

    internal static (GogPreparedOriginalInstall? Base, GogPreparedDlcApprovals? Dlcs) CapturePreparedInstallation(
        DownloadSettings settings, DownloadJob job, IReadOnlyCollection<string> reapplyProducts)
    {
        if (job is not { State: DownloadState.InstallationPending, StoreGameId: { } product, Revision.Length: 64, PayloadRevision: not null, PayloadReady: true } ||
            job.ArchiveTarget != GogArchiveTarget.Capture(settings) ||
            GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid()) is not { } authorization ||
            job.ArchiveInstallConsent != authorization.Consent ||
            CaptureOriginalScope(settings, authorization.Operation, [product]) is not { } scope) return default;

        var dlcs = job.Kind == DownloadKind.Update ? scope.Claims.Where(c => c.ProductId != product &&
            reapplyProducts.Contains(c.ProductId) &&
            (job.Platform == null || job.Platform == GogInstallerArchive.GetPlatformName(c.Variant.Platform))).ToImmutableArray() : [];
        return (scope.Claims.Any(c => c.ProductId == product)
                ? CapturePreparedOriginals(settings, job, product, authorization.Consent, scope) : null,
            dlcs.IsEmpty ? null : new(authorization.Consent, scope with { Claims = dlcs }));
    }

    private static GogPreparedOriginalInstall? CapturePreparedOriginals(DownloadSettings settings, DownloadJob job,
        string product, Guid consent, GogOriginalScope scope)
    {
        try
        {
            using var archive = Open(settings);
            var manifest = Read(archive);
            if (manifest.Status != GogArchiveManifestStatus.Ready ||
                manifest.Assignments.FirstOrDefault(a => a.ProductId == product) is not { } assignment) return null;
            var receipts = new List<GogArchivePackageReceipt>();
            var issues = new List<GogArchiveReceiptIssue>();
            ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, CancellationToken.None);
            // Provider-backed queued payloads may be pinned by the provider revision or the local payload digest.
            var matches = receipts.Where(r => r.Assignment.ProductId == product && r.PackageRevision == job.Revision &&
                (job.PayloadRevision == r.PackageRevision || job.PayloadRevision == r.PayloadRevision) &&
                (job.Platform == null || job.Platform == GogInstallerArchive.GetPlatformName(r.Platform)) &&
                r.Evidence == GogArchiveReceiptEvidence.Provider && IsManagedPublishedGeneration(r) &&
                r.Cleanup == null && IsCurrentReceiptAssignment(archive, manifest, r)).ToArray();
            if (issues.Count != 0) return null;
            if (matches.Length == 0 && !receipts.Any(r => r.Assignment.ProductId == product && r.PackageRevision == job.Revision))
            {
                var possible = scope.Claims.Where(c => c.ProductId == product &&
                    (job.Platform == null || job.Platform == GogInstallerArchive.GetPlatformName(c.Variant.Platform))).ToImmutableArray();
                return possible.IsEmpty ? null : new(consent, null, null, scope with { Claims = possible });
            }
            if (matches.Length != 1 || matches[0] is not { GroupId: { } group } receipt ||
                receipts.Any(r => r.Replaces.Any(link => link.GenerationId == receipt.GenerationId)) ||
                scope.For(product, new(receipt.Platform, receipt.Language!, group)) is not { } applicable) return null;
            var canRebind = settings.GogCleanupFileSystem != null &&
                settings.GogCleanupFileSystem == archive.Directory.ReadExtFileSystemBinding();
            if (settings.GogCleanupFileSystem != null && !canRebind) return null;
            using var source = archive.OpenDirectory(receipt.SourceDirectory);
            if (source == null || receipt.SourceIdentity is not { } expected || !SameCleanupEntry(expected, source.Identity, canRebind) ||
                !MatchFiles(source, receipt, canRebind) || archive.FindDirectory(receipt.SourceDirectory) != source.Identity) return null;
            archive.Verify();
            return new(consent, receipt.GenerationId, receipt.VerifiedUtc, applicable);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { return null; }
    }

    private static ImmutableArray<GogOriginalClaim> PlannedClaims(Archive archive, DownloadSettings settings, IReadOnlyCollection<string> products,
        Dictionary<GogOriginalKey, GogOriginalDecision> decisions)
    {
        if (decisions.Count == 0) return [];
        var manifest = Read(archive);
        if (manifest.Status != GogArchiveManifestStatus.Ready) return [];
        var ids = manifest.Assignments.Where(a => products.Contains(a.ProductId) ||
            a.BaseProductId != null && products.Contains(a.BaseProductId)).Select(a => a.ProductId).ToHashSet();
        var candidates = decisions.Values.Where(d => d.CanAuthorize && ids.Contains(d.Key.ProductId)).ToArray();
        // An adopted generation can have no local parts in the decision document.
        // In that case the current full fingerprint determines which generation can be planned.
        var checkedGenerations = candidates.Any(d => d.Generation != null) ?
            OriginalSets(archive, settings, ReadOverview(archive, CancellationToken.None), decisions, CancellationToken.None, ids)
                .Where(set => set.Approved).Select(set => set.Decision!.Revision).ToHashSet() : [];
        return candidates.Where(d => d.Generation == null || checkedGenerations.Contains(d.Revision))
            .Select(d => new GogOriginalClaim(d.Revision, d.Key.ProductId, d.Variant!)).ToImmutableArray();
    }

    // Interactive installs have no queue record. Pin their operation to the decision revisions
    // before starting. Publication transfers the evidence to the new receipt. An abandoned plan
    // alone can never authorize removal.
    internal Task<GogOriginalScope?> RecordDirectPlanAsync(DownloadSettings settings, Guid operation,
        IReadOnlyCollection<string> products) => Task.Run<GogOriginalScope?>(async () =>
    {
        try
        {
            using var archive = Open(settings);
            if (settings.CleanupConsentFor(archive.Id) == null || archive.Directory.ObserveFile(OriginalsFile) == null)
                return null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            FileStream? acquired;
            while ((acquired = archive.TryExistingLease(true, out var exists)) == null)
            {
                if (!exists || clock.Elapsed >= TimeSpan.FromSeconds(5)) return null;
                await Task.Delay(50).ConfigureAwait(false);
            }
            using var lease = acquired;
            var decisions = ReadDecisions(archive, out var stamp);
            var claims = PlannedClaims(archive, settings, products, decisions);
            if (claims.IsEmpty) return null;
            var included = claims.Select(c => c.Revision).ToHashSet();
            foreach (var d in decisions.Values.Where(d => included.Contains(d.Revision)).ToArray())
                decisions[d.Key] = d with { DirectPlans = d.DirectPlans.IsDefault ? [operation] : d.DirectPlans.Add(operation) };
            WriteDecisions(archive, decisions, stamp, archive.VerifyLease);
            return new(operation, claims);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { return null; }
    });

    internal Task FinishDirectPlanAsync(GogArchiveInstallAuthorization authorization) => Task.Run(() =>
    {
        try
        {
            using var archive = Open(authorization.Target.ToSelection());
            using var lease = archive.TryExistingLease(true, out _);
            if (lease == null) return;
            var decisions = ReadDecisions(archive, out var stamp);
            var planned = decisions.Values.Where(d => !d.DirectPlans.IsDefault && d.DirectPlans.Contains(authorization.Operation)).ToArray();
            if (planned.Length == 0) return;
            foreach (var d in planned)
            {
                var remaining = d.DirectPlans.Remove(authorization.Operation);
                decisions[d.Key] = d with { DirectPlans = remaining.IsEmpty ? default : remaining };
            }
            WriteDecisions(archive, decisions, stamp, archive.VerifyLease);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { /* Stale plan IDs grant no authority. */ }
    });

    private void WriteDecisions(Archive archive, Dictionary<GogOriginalKey, GogOriginalDecision> decisions,
        LinuxFileSystemHelper.FileStamp? expected, Action check, bool establishAuthority = false)
    {
        var bytes = SerializeDecisions(archive.Id, decisions);
        if (establishAuthority || archive.Directory.ObserveFile(OriginalAuthorityFile) != null)
            WriteAuthority(archive.Directory, bytes, () => { archive.VerifyLease(); CheckExpected(); });
        Write(archive, OriginalsFile, expected?.Identity, bytes, () => { }, CheckExpected,
            archive.Directory);

        void CheckExpected()
        {
            check();
            if (archive.Directory.ObserveFile(OriginalsFile) != expected)
                throw new IOException("Original installer decisions changed.");
        }
    }

    private static byte[] SerializeDecisions(string archiveId, Dictionary<GogOriginalKey, GogOriginalDecision> decisions)
    {
        // Never publish an invalidated historical approval as part of a newly confirmed document.
        var entries = decisions.Values.Select(item => item.AuthorityProtected
                ? Withdraw(item) with { Revision = item.Revision } : item)
            .OrderBy(x => x.Key.ProductId, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Installer.Directory, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Installer.FileName, StringComparer.Ordinal).ToImmutableArray();
        var doc = new GogOriginalDocument(1, archiveId, entries, DecisionHash(new { ArchiveId = archiveId, Entries = entries }));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
        if (bytes.Length > MaxOriginalBytes)
            throw new InvalidDataException("Original installer decisions exceed the archive limit.");
        return bytes;
    }

    private void WriteAuthority(LinuxFileSystemHelper.DirectoryHandle directory, byte[] bytes, Action verify)
    {
        GogArchivePublication.RequirePersistentFileSystem(directory);
        var expected = directory.ObserveFile(OriginalAuthorityFile);
        WriteMetadata(directory, OriginalAuthorityFile, expected?.Identity, bytes, () => { }, verify, () =>
        {
            if (directory.ObserveFile(OriginalAuthorityFile) != expected)
                throw new IOException("Original installer authority changed.");
        }, publishNew: expected == null);
    }

    private void ProtectOriginalsBeforeMarkerRestore(LinuxFileSystemHelper.DirectoryHandle directory,
        string archiveId, Action verify)
    {
        var saved = ReadDecisionDocument(directory, archiveId, OriginalAuthorityFile, out _, out _);
        try
        {
            var decisions = ReadDecisionDocument(directory, archiveId, OriginalsFile, out _, out _);
            saved = ProtectHistoricalDecisions(decisions, saved);
        }
        catch (Exception ex) when (ex is InvalidDataException || IsFileError(ex)) { }
        foreach (var item in saved.Values.Where(item => item.Kind == GogOriginalDecisionKind.Approved).ToArray())
            saved[item.Key] = Withdraw(item);
        WriteAuthority(directory, SerializeDecisions(archiveId, saved), verify);
    }

    private static void ConfirmOriginalDecisionStorage(Archive archive, LinuxFileSystemHelper.FileStamp? decisions,
        LinuxFileSystemHelper.FileStamp? authority)
    {
        Confirm(OriginalsFile, decisions);
        Confirm(OriginalAuthorityFile, authority);
        archive.Directory.Flush();
        archive.VerifyLease();
        if (archive.Directory.ObserveFile(OriginalsFile) != decisions ||
            archive.Directory.ObserveFile(OriginalAuthorityFile) != authority)
            throw new CleanupStateException();

        void Confirm(string name, LinuxFileSystemHelper.FileStamp? stamp)
        {
            if (stamp is not { } expected) return;
            using var file = archive.Directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, expected.Identity, out _);
            if (archive.Directory.ObserveOpenedFile(file) != expected)
                throw new CleanupStateException();
            GogArchivePublication.FlushFile(file, name, null);
        }
    }

    private static GogOriginalDecision Withdraw(GogOriginalDecision item) => item with
    {
        Revision = Guid.NewGuid(), Kind = GogOriginalDecisionKind.Revoked, Variant = null,
        DirectPlans = default, AuthorityProtected = false
    };

    private void RevokeOriginals(Archive archive, Func<GogOriginalDecision, bool>? affected = null,
        bool restoring = true)
    {
        var saved = ReadDecisionDocument(archive.Directory, archive.Id, OriginalAuthorityFile, out _, out _);
        Dictionary<GogOriginalKey, GogOriginalDecision> entries;
        LinuxFileSystemHelper.FileStamp? stamp;
        try { entries = ReadDecisions(archive, out stamp); }
        catch (Exception ex) when (ex is InvalidDataException || IsFileError(ex) && ex is not GogArchiveVolumeException)
        {
            // The damaged input remains available for diagnosis. Fence off its historical copies first.
            foreach (var item in saved.Values.Where(item => item.Kind == GogOriginalDecisionKind.Approved).ToArray())
                saved[item.Key] = Withdraw(item);
            WriteAuthority(archive.Directory, SerializeDecisions(archive.Id, saved), archive.VerifyLease);
            return;
        }
        var changed = false;
        foreach (var item in entries.Values.ToArray())
        {
            if (item.Kind != GogOriginalDecisionKind.Approved || affected?.Invoke(item) == false)
                continue;
            entries[item.Key] = Withdraw(item);
            changed = true;
        }
        if (changed || restoring && stamp != null)
            WriteDecisions(archive, entries, stamp, archive.VerifyLease, establishAuthority: true);
        else if (restoring)
            WriteAuthority(archive.Directory, SerializeDecisions(archive.Id, entries), archive.VerifyLease);
    }

    private static bool BindingChanged(Archive archive, GogOriginalDecision decision, GogArchiveManifestSnapshot previous,
        GogArchiveManifest next)
    {
        var key = decision.Key;
        var before = previous.Assignments.FirstOrDefault(a => a.ProductId == key.ProductId);
        var after = next.Assignments.FirstOrDefault(a => a.ProductId == key.ProductId);
        if (before == null || after == null || !SameBinding(before, after) ||
            before.BoundInstallers.Contains(key.Installer) != after.BoundInstallers.Contains(key.Installer) ||
            !after.BoundInstallers.Contains(key.Installer) && !after.HasDirectoryScope)
            return true;

        var claimed = next.Assignments.Where(a => a.ProductId != key.ProductId).SelectMany(a => a.BoundInstallers)
            .Where(r => StringComparer.OrdinalIgnoreCase.Equals(r.Directory, key.Installer.Directory)).Select(r => r.FileName);
        if (!next.IgnoredImports.IsDefaultOrEmpty)
            claimed = claimed.Concat(next.IgnoredImports.Where(i => StringComparer.OrdinalIgnoreCase.Equals(i.Directory, key.Installer.Directory))
                .SelectMany(i => i.Files));
        var names = claimed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0) return false;
        if (names.Contains(key.Installer.FileName)) return true;
        if (decision.Generation is not { } generation)
            return decision.LocalParts.Any(p => names.Contains(p.Name));
        var receipt = FindReceipt(archive, after.RelativePath, GogArchivePackageReceipt.Prefix + generation + ".json");
        return receipt == null || receipt.Files.Any(p => names.Contains(p.RelativePath));
    }

    internal Task<IReadOnlyList<GogOriginalSet>> ReadOriginalsAsync(DownloadSettings selection,
        CancellationToken ct = default) => Task.Run<IReadOnlyList<GogOriginalSet>>(() =>
    {
        using var archive = Open(selection);
        var manifest = Read(archive);
        if (manifest.Status == GogArchiveManifestStatus.Missing)
            return [];
        using var lease = archive.TryExistingLease(false, out _) ?? throw new IOException("Archive unavailable.");
        var decisions = ReadDecisions(archive, out var stamp);
        var overview = ReadOverview(archive, ct);
        if (overview.Manifest.Status != GogArchiveManifestStatus.Ready)
            throw new IOException("Archive unavailable.");
        var sets = OriginalSets(archive, selection, overview, decisions, ct);
        archive.VerifyLease();
        if (archive.Directory.ObserveFile(OriginalsFile) != stamp)
            throw new IOException("Original installer decisions changed.");
        return sets;
    }, ct);

    private static List<GogOriginalSet> OriginalSets(Archive archive, DownloadSettings selection, GogArchiveOverview overview,
        Dictionary<GogOriginalKey, GogOriginalDecision> decisions, CancellationToken ct, IReadOnlySet<string>? products = null)
    {
        var result = new List<GogOriginalSet>();
        var manifest = overview.Manifest;
        var marker = archive.Directory.ObserveFile(GogArchiveVolume.MarkerName) ?? throw new IOException("Missing volume marker.");
        var fileSystem = archive.Directory.ReadExtFileSystemBinding();
        if (selection.GogCleanupFileSystem != null && selection.GogCleanupFileSystem != fileSystem)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeDifferent);
        var rebindReceipt = fileSystem != null && fileSystem == selection.GogCleanupFileSystem;
        if (!overview.Receipts.Any(r => r.Origin == GogArchiveReceiptOrigin.Adopted && !r.IsFullyRemoved) &&
            !manifest.Assignments.Any(assignment => !assignment.BoundInstallers.IsDefaultOrEmpty))
            return result;
        var activeByProduct = overview.Receipts.Where(r => !r.IsFullyRemoved).ToLookup(r => r.Assignment.ProductId, StringComparer.Ordinal);
        var paths = new CleanupPathComparer();
        var receipts = overview.Receipts.SelectMany(r => r.Files.Select(f => (File: (r.SourceDirectory, f.RelativePath), Receipt: r)))
            .ToLookup(x => x.File, x => x.Receipt, paths);
        var bound = manifest.Assignments.SelectMany(a => a.BoundInstallers.Select(r => (File: (r.Directory, r.FileName), Assignment: a)))
            .ToLookup(x => x.File, x => x.Assignment.ProductId, paths);
        var ignored = manifest.IgnoredImports.SelectMany(i => i.Files.Select(f => (i.Directory, f))).ToHashSet(paths);
        var reviewing = overview.Receipts.SelectMany(receipt => receipt.OriginalPublications()
            .Where(publication => publication.Completion == GogOriginalCompletion.ReviewedRemoval)
            .SelectMany(publication => publication.Originals)
            .Select(link => (Link: link, Key: new GogOriginalKey(receipt.Assignment.ProductId, link.Installer))))
            .Where(entry => !IsCompletedOriginalRemoval(entry.Link.Generation == null ? entry.Link.Progress : overview.Receipts
                .FirstOrDefault(previous => previous.GenerationId == entry.Link.Generation)?.Cleanup, entry.Link) ||
                entry.Link.Reviewed is { } evidence && ReviewedEvidenceCurrent(evidence, decisions.GetValueOrDefault(entry.Key), overview, rebindReceipt))
            .Select(entry => entry.Key).ToHashSet();
        var unpublishedNames = PendingParts(overview.Issues);
        foreach (var assignment in manifest.Assignments.Where(assignment => products == null || products.Contains(assignment.ProductId)))
        {
            var owned = activeByProduct[assignment.ProductId];
            var references = assignment.BoundInstallers.Concat(owned.Where(r => r.Origin == GogArchiveReceiptOrigin.Adopted)
                .SelectMany(r => r.Files.Where(f => IsInstallerEntry(f.RelativePath)).Select(f => new GogArchiveInstallerReference(r.SourceDirectory, f.RelativePath))));
            foreach (var reference in references.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                if (unpublishedNames[reference.Directory].Contains(reference.FileName, StringComparer.OrdinalIgnoreCase))
                    continue;
                var records = receipts[(reference.Directory, reference.FileName)].ToArray();
                if (records.Length > 0 && records.All(r => r.Origin == GogArchiveReceiptOrigin.Downloaded))
                    continue;
                var receipt = records.Length == 1 ? records[0] : null;
                var key = new GogOriginalKey(assignment.ProductId, reference);
                var platform = receipt?.Platform ?? (reference.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? GogInstallPlatform.Windows : GogInstallPlatform.Linux);
                var parts = ImmutableArray.CreateBuilder<GogOriginalPart>();
                LinuxFileSystemHelper.EntryIdentity? directoryId = null;
                GogOriginalProtectionReason? protection = null;
                var additionalProtection = ImmutableArray.CreateBuilder<GogOriginalProtectionReason>();
                if (records.Length > 1 || receipt != null && receipt.Assignment.ProductId != assignment.ProductId)
                    Protect(GogOriginalProtection.SharedFile, reference.FileName);
                if (!IsInstallerEntry(reference.FileName)) Protect(GogOriginalProtection.UnsupportedFile, reference.FileName);
                if (HasRelevantCleanupIssue(overview, reference.Directory, assignment.RelativePath))
                    Protect(GogOriginalProtection.Metadata);
                if (receipt != null && receipt.Origin != GogArchiveReceiptOrigin.Adopted)
                    Protect(GogOriginalProtection.ManagedGeneration);
                if (receipt?.Cleanup?.HasRemoval == true) Protect(GogOriginalProtection.CleanupStarted);
                try
                {
                    using var dir = archive.OpenDirectory(reference.Directory);
                    if (dir == null)
                        Protect(GogOriginalProtection.MissingDirectory, reference.Directory);
                    else
                    {
                        directoryId = dir.Identity;
                        var names = ReadExplicitInstallerFiles(dir, reference);
                        if (receipt != null)
                        {
                            var documented = receipt.Files.Select(f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
                            if (names.Count == 0 || names.Any(n => !documented.Contains(n)) || !documented.Contains(reference.FileName) ||
                                documented.Count(IsInstallerEntry) != 1)
                                Protect(GogOriginalProtection.IncompleteSet);
                            if (ReceiptDirectoryProtection(receipt.SourceIdentity, dir.Identity, rebindReceipt) is { } directoryProtection)
                                Protect(directoryProtection);
                            names = documented.Order(StringComparer.Ordinal).ToArray();
                        }
                        else if (OriginalBindingProtection(manifest, assignment, reference, names) is { } reason)
                            Protect(reason);
                        foreach (var name in names.Order(StringComparer.Ordinal))
                        {
                            var file = (reference.Directory, name);
                            var recorded = receipt?.Files.FirstOrDefault(f => f.RelativePath == name);
                            if (ignored.Contains(file)) Protect(GogOriginalProtection.IgnoredFile, name);
                            if (receipts[file].Any(other => other != receipt)) Protect(GogOriginalProtection.SharedFile, name);
                            if (bound[file].Any(id => id != key.ProductId || name != reference.FileName))
                                Protect(GogOriginalProtection.ConflictingAssignment, name);
                            try
                            {
                                if (dir.ObserveFile(name) is not { Size: > 0 } stamp)
                                    Protect(GogOriginalProtection.IncompleteSet, name);
                                else
                                {
                                    if (recorded != null)
                                        RecordReceiptFileProtection(recorded, stamp, rebindReceipt, Protect);
                                    parts.Add(new(name, stamp, recorded?.Sha256));
                                }
                            }
                            catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                            { Protect(GogOriginalProtection.UnsafeFile, name); }
                        }
                    }
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                { Protect(GogOriginalProtection.UnsafeFile, reference.Directory); }
                var files = parts.ToImmutable();
                if (files.IsEmpty || !files.Any(f => f.Name == reference.FileName))
                    Protect(GogOriginalProtection.IncompleteSet, reference.FileName);
                if (reviewing.Contains(key))
                    Protect(GogOriginalProtection.CleanupStarted);

                void Protect(GogOriginalProtection reason, string? file = null)
                {
                    var observed = new GogOriginalProtectionReason(reason, file);
                    if (protection == null)
                        protection = observed;
                    else if (protection != observed && !additionalProtection.Contains(observed))
                        additionalProtection.Add(observed);
                }
                var proven = ProvenOriginalVariant(receipt, owned);
                var fingerprint = OriginalFingerprint(archive.Id, fileSystem, marker, directoryId, key, assignment,
                    receipt?.GenerationId, proven, files);
                var decision = decisions.GetValueOrDefault(key);
                var historical = protection == null && decision is { Kind: GogOriginalDecisionKind.Approved } &&
                    decision.Fingerprint != fingerprint &&
                    decision.Fingerprint == OriginalFingerprint(archive.Id, fileSystem, marker, directoryId, key, assignment,
                        receipt?.GenerationId, proven, files, includeMode: false);
                result.Add(new(key, assignment.ProductTitle ?? assignment.ProductId, receipt?.VersionLabel ??
                    GogArchiveImportNames.ReadImportName(reference.FileName, assignment.ProductTitle).DisplayVersion, platform,
                    receipt?.GenerationId, fingerprint, files, protection, proven, decision, assignment.BaseProductId, fileSystem, historical)
                {
                    AdditionalProtection = additionalProtection.ToImmutable()
                });
            }
        }
        // A missing binding cannot support approval. Keep outstanding decisions accessible for revocation.
        var represented = result.Select(s => s.Key).ToHashSet();
        foreach (var old in decisions.Values.Where(d => d.Kind is GogOriginalDecisionKind.Approved or GogOriginalDecisionKind.Revoked &&
            (products == null || products.Contains(d.Key.ProductId)) && !represented.Contains(d.Key)))
        {
            var assignment = manifest.Assignments.FirstOrDefault(a => a.ProductId == old.Key.ProductId);
            var platform = old.Variant?.Platform ?? (old.Key.Installer.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? GogInstallPlatform.Windows : GogInstallPlatform.Linux);
            result.Add(new(old.Key, assignment?.ProductTitle ?? $"GOG {old.Key.ProductId}", null, platform,
                old.Generation, old.Fingerprint, old.Parts, new(GogOriginalProtection.MissingBinding), null, old));
        }
        return result;
    }

    private static GogOriginalProtection? ReceiptDirectoryProtection(LinuxFileSystemHelper.EntryIdentity? recorded,
        LinuxFileSystemHelper.EntryIdentity actual, bool canRebind)
    {
        if (recorded is not { } expected)
            return GogOriginalProtection.MissingRecordedDirectory;
        if (SameCleanupEntry(expected, actual, canRebind))
            return null;
        return GogArchiveRecordedFileStamp.SameLocalIdentity(expected, actual)
            ? GogOriginalProtection.UnconfirmedMount : GogOriginalProtection.ChangedDirectory;
    }

    private static void RecordReceiptFileProtection(GogArchiveReceiptPart part, LinuxFileSystemHelper.FileStamp actual,
        bool canRebind, Action<GogOriginalProtection, string?> protect)
    {
        var expected = part.FileIdentity;
        var hasMode = part.RecordedFileIdentity.HasMode;
        if (hasMode && SameCleanupStamp(expected, actual, canRebind))
            return;

        // Classify a mount change independently of the remaining historical fields.
        var mountDiffers = !canRebind && expected.Identity.MountId != actual.Identity.MountId;
        if (!part.RecordedFileIdentity.Evidence.Matches(actual,
                canRebind ? ArchiveBinding.ConfirmedFileSystem : ArchiveBinding.Remounted))
            protect(GogOriginalProtection.ChangedFile, part.RelativePath);
        if (mountDiffers)
            protect(GogOriginalProtection.UnconfirmedMount, null);
        if (!hasMode)
            protect(GogOriginalProtection.MissingRecordedMode, part.RelativePath);
    }

    private static string OriginalFingerprint(string archiveId, string? fileSystem, LinuxFileSystemHelper.FileStamp marker,
        LinuxFileSystemHelper.EntryIdentity? directoryId, GogOriginalKey key, GogArchiveAssignment assignment,
        string? generation, GogOriginalVariant? proven, IEnumerable<GogOriginalPart> files, bool includeMode = true)
    {
        // A confirmed ext filesystem and root inode survive remounts. Within this operation
        // actual handles, mount IDs and stamps are always checked in full.
        LinuxFileSystemHelper.EntryIdentity StableId(LinuxFileSystemHelper.EntryIdentity id) => fileSystem == null
            ? id : id with { MountId = 0, DeviceMajor = 0, DeviceMinor = 0 };
        GogArchiveRecordedFileStamp StableStamp(LinuxFileSystemHelper.FileStamp stamp) =>
            new(stamp with { Identity = StableId(stamp.Identity) }, includeMode);
        return DecisionHash(new
        {
            Id = archiveId, fileSystem, Marker = StableStamp(marker),
            Directory = directoryId is { } id ? StableId(id) : (LinuxFileSystemHelper.EntryIdentity?)null,
            key, assignment.RelativePath, assignment.BaseProductId, Generation = generation, Proven = proven?.IsConcrete == true ? proven : null,
            Files = files.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new { p.Name, Stamp = StableStamp(p.Stamp), p.Sha256 })
        });
    }

    private static GogOriginalProtection? OriginalBindingProtection(GogArchiveManifestSnapshot manifest, GogArchiveAssignment assignment,
        GogArchiveInstallerReference reference, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
            return GogOriginalProtection.IncompleteSet;
        if (!assignment.BoundInstallers.Contains(reference) ||
            !IncludesInstaller(manifest.Assignments, assignment, reference.Directory, names))
            return GogOriginalProtection.ConflictingAssignment;
        if (ContainsDirectory(FromDirectory(assignment.RelativePath, VersionsDirectoryName), reference.Directory))
            return GogOriginalProtection.ManagedGeneration;

        var description = reference.Directory + "/" + Path.GetFileNameWithoutExtension(reference.FileName);
        if (GogArchiveImportNames.Title(description).Split(' ').Any(t =>
            t is "mod" or "mods" or "modpack" or "trainer" or "uninstaller" or "patch"))
            return GogOriginalProtection.AuxiliaryInstaller;
        var prefix = Path.GetFileNameWithoutExtension(reference.FileName) + "-";
        var numbered = names.Where(n => n.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) &&
                n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(n => int.TryParse(Path.GetFileNameWithoutExtension(n).AsSpan(prefix.Length), out var number) ? number : -1)
            .Order().ToArray();
        return numbered.SequenceEqual(Enumerable.Range(1, numbered.Length)) ? null : GogOriginalProtection.IncompleteSet;
    }

    private static GogOriginalVariant? ProvenOriginalVariant(GogArchivePackageReceipt? receipt, IEnumerable<GogArchivePackageReceipt> history)
    {
        if (receipt == null) return null;
        if (receipt.Evidence == GogArchiveReceiptEvidence.Provider)
            return new(receipt.Platform, receipt.Language, string.IsNullOrWhiteSpace(receipt.GroupId) ? null : receipt.GroupId);
        // A historical receipt can corroborate an entire provider payload, even after a rename.
        // Only attributes shared by every matching provider receipt are established.
        static IEnumerable<(long Size, string Digest)> Payload(GogArchivePackageReceipt package) =>
            package.Files.Select(f => (f.Size, Digest: f.Sha256.ToUpperInvariant())).OrderBy(f => f.Size)
                .ThenBy(f => f.Digest, StringComparer.Ordinal);
        var payload = Payload(receipt).ToArray();
        var matches = history.Where(r => r.Platform == receipt.Platform && r.Evidence == GogArchiveReceiptEvidence.Provider &&
            r.Files.Length == receipt.Files.Length && Payload(r).SequenceEqual(payload)).ToArray();
        if (matches.Length == 0) return null;
        var language = matches.Select(r => r.Language).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var group = matches.Select(r => string.IsNullOrWhiteSpace(r.GroupId) ? null : r.GroupId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return new(receipt.Platform, language is [var knownLanguage] ? knownLanguage : null, group is [var knownGroup] ? knownGroup : null);
    }

    internal Task SaveOriginalsAsync(DownloadSettings selection, IReadOnlyList<GogOriginalSelection> choices,
        IProgress<long>? bytesRead = null, CancellationToken ct = default, IProgress<int>? setsSaved = null) => Task.Run(async () =>
    {
        using var archive = Open(selection);
        var withdrawing = choices.Any(c => c.Kind != GogOriginalDecisionKind.Approved &&
            (c.Set.Decision?.Kind == GogOriginalDecisionKind.Approved || selection.ConfirmedGogImportedCleanupConsent != null));
        using var lease = await AcquireDecisionLeaseAsync(archive, withdrawing, ct).ConfigureAwait(false);
        var overview = ReadOverview(archive, ct);
        if (overview.Manifest.Status != GogArchiveManifestStatus.Ready)
            throw new IOException("Archive unavailable.");
        var decisions = ReadDecisions(archive, out var stamp);
        var current = OriginalSets(archive, selection, overview, decisions, ct).ToDictionary(s => s.Key);
        var deferWrite = choices.All(c => c.Kind != GogOriginalDecisionKind.Approved);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long total = 0;
        var saved = 0;
        var lastCheck = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            foreach (var choice in choices)
            {
                ct.ThrowIfCancellationRequested();
                var selected = choice.Set;
                if (!current.TryGetValue(selected.Key, out var set) || choice.Kind != GogOriginalDecisionKind.Revoked && set.Fingerprint != selected.Fingerprint ||
                    !SameDecision(decisions.GetValueOrDefault(set.Key), selected.Decision) ||
                    !Enum.IsDefined(choice.Kind) || choice.Kind == GogOriginalDecisionKind.Consumed)
                    throw new IOException("The reviewed installer set changed.");
                var approve = choice.Kind == GogOriginalDecisionKind.Approved;
                if (approve && (set.Protected || choice.Variant?.IsValid != true || !choice.Variant.Respects(set.ApprovalVariant)))
                    throw new IOException("The installer or variant cannot be approved.");
                using var dir = approve ? archive.OpenDirectory(set.Key.Installer.Directory) : null;
                var local = set.Current && set.Decision is { HasRecordedModes: true, AuthorityProtected: false } existing
                    ? existing.LocalParts : [];
                if (approve && set.Generation == null && local.IsEmpty)
                {
                    var hashed = ImmutableArray.CreateBuilder<GogOriginalDecisionPart>();
                    foreach (var part in set.Parts)
                    {
                        using var stream = dir!.OpenRegularFile(part.Name, FileMode.Open, FileAccess.Read, part.Stamp.Identity, out _);
                        var digest = await ReadFileDigestsAsync(stream, part.Stamp.Size, buffer, count =>
                        {
                            total += count;
                            ct.ThrowIfCancellationRequested();
                            if (lastCheck.ElapsedMilliseconds >= 150)
                            {
                                bytesRead?.Report(total);
                                archive.VerifyLease();
                                lastCheck.Restart();
                            }
                        }, ct, includeMd5: false).ConfigureAwait(false);
                        bytesRead?.Report(total);
                        ct.ThrowIfCancellationRequested();
                        if (digest == null || dir.ObserveOpenedFile(stream) != part.Stamp)
                            throw new IOException("The selected file changed.");
                        hashed.Add(GogOriginalDecisionPart.FromCurrent(part with { Sha256 = digest.Value.Sha256 }));
                    }
                    local = hashed.ToImmutable();
                }
                var revision = Guid.NewGuid();
                var next = !approve && set.Decision is { } recorded
                    ? recorded with { Revision = revision, Kind = choice.Kind, Variant = null, DirectPlans = default }
                    : new GogOriginalDecision(set.Key, revision, choice.Kind, set.Fingerprint, set.Generation, approve ? choice.Variant : null, local);
                decisions[set.Key] = next;
                if (deferWrite) continue;
                WriteDecisions(archive, decisions, stamp, () =>
                {
                    VerifyManifest();
                    if (approve && (dir == null || archive.FindDirectory(set.Key.Installer.Directory) != dir.Identity ||
                        set.Parts.Any(p => dir.ObserveFile(p.Name) != p.Stamp) ||
                        !SameOriginalParts(dir, set) ||
                        !MatchesOriginalReceiptIndex(archive, overview)))
                        throw new IOException("The approved files changed.");
                }, establishAuthority: withdrawing);
                stamp = archive.Directory.ObserveFile(OriginalsFile);
                setsSaved?.Report(++saved);
            }
            if (deferWrite && choices.Count != 0)
            {
                WriteDecisions(archive, decisions, stamp, VerifyManifest, establishAuthority: withdrawing);
                setsSaved?.Report(choices.Count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        void VerifyManifest()
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSameArchive(archive, overview.Manifest) || archive.Directory.ObserveFile(GogArchiveManifest.FileName) != overview.ManifestStamp)
                throw new IOException("The archive binding changed.");
        }
    }, ct);

    private static bool SameOriginalParts(LinuxFileSystemHelper.DirectoryHandle dir, GogOriginalSet set)
    {
        var names = ReadExplicitInstallerFiles(dir, set.Key.Installer);
        return names.Count > 0 && (set.Generation != null || names.Count == set.Parts.Length) &&
            names.All(name => set.Parts.Any(part => part.Name == name));
    }

    private static bool MatchesOriginalReceiptIndex(Archive archive, GogArchiveOverview overview)
    {
        foreach (var (path, observed) in overview.Directories)
        {
            using var dir = archive.OpenDirectory(path);
            if (dir == null && observed.Stamp == null)
                continue;
            if (dir == null || dir.Identity != observed.Stamp?.Identity ||
                dir.ObserveDirectory() != observed.Stamp &&
                !dir.EnumerateNames().Where(IsReceiptName).ToHashSet(StringComparer.Ordinal).SetEquals(observed.Metadata.Select(m => m.Name)) ||
                observed.Metadata.Any(m => dir.ObserveFile(m.Name) != m.Stamp))
                return false;
        }
        return true;
    }
}
