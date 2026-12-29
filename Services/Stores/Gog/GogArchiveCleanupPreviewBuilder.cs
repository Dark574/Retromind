using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Services.Stores.Gog.GogArchiveCleanupRules;
using static Retromind.Services.Stores.Gog.GogArchiveStructure;

namespace Retromind.Services.Stores.Gog;

// Classify the complete snapshot. Only the store can authorize and execute removal against live files.
internal static class GogArchiveCleanupPreviewBuilder
{
    internal static GogArchiveCleanupPreview Build(DownloadSettings selection, GogArchiveOverview overview,
        IReadOnlyDictionary<GogArchiveSuppressionKey, GogArchiveSuppression>? suppressions,
        IReadOnlySet<string> rollbacks, CancellationToken ct)
    {
        var consent = overview.Manifest.ArchiveId is { } id ? selection.CleanupConsentFor(id) : null;
        var edges = overview.Receipts.Where(r => r.Replacement != null).ToLookup(r => r.Replacement!.Previous.GenerationId, StringComparer.Ordinal);
        var variants = overview.Receipts.Where(r => r.Evidence == GogArchiveReceiptEvidence.Provider &&
            !r.HasRemoval && r.Pending == null).ToLookup(r => (r.Assignment.ProductId, r.Platform, r.Language, r.GroupId));
        var references = IndexFiles(overview);
        var ignored = IgnoredPaths(overview);
        var protectedReplacements = CleanupProtectedReplacements(overview.Receipts);
        var rows = new List<GogArchiveCleanupRow>(overview.Receipts.Count);
        foreach (var receipt in overview.Receipts)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = receipt.ActiveParts().Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Size));
            var candidates = edges[receipt.GenerationId].Take(2).ToArray();
            var replacement = candidates.Length == 1 ? candidates[0] : null;
            Guid? importedConsent = null;
            var reason = GogArchiveCleanupReason.None;
            if (receipt.Cleanup?.Steps.Any(s => s.State == GogArchiveCleanupStepState.Uncertain) == true ||
                receipt.RemovalHistory is { UncertainParts.IsDefaultOrEmpty: false }) reason = GogArchiveCleanupReason.UncertainOutcome;
            else if (protectedReplacements.Contains(receipt.GenerationId)) reason = GogArchiveCleanupReason.ReplacementInUse;
            else if (overview.Issues.Count != 0) reason = GogArchiveCleanupReason.ArchiveChanged;
            else if (receipt.Origin == GogArchiveReceiptOrigin.Restored) reason = GogArchiveCleanupReason.RestoredReceipt;
            else if (receipt.Evidence != GogArchiveReceiptEvidence.Provider || string.IsNullOrWhiteSpace(receipt.GroupId)) reason = GogArchiveCleanupReason.InsufficientEvidence;
            else if (candidates.Length == 0)
                reason = UnlinkedCleanupReason(receipt, variants[(receipt.Assignment.ProductId, receipt.Platform, receipt.Language, receipt.GroupId)]);
            else if (replacement == null || replacement.Replacement!.Previous != GogArchivePredecessor.From(receipt) ||
                !replacement.IsReplacementFor(receipt) || !HasOrderedReplacement(replacement, receipt) || replacement.Pending != null || replacement.HasRemoval)
                reason = GogArchiveCleanupReason.InvalidRelationship;
            else if (receipt.Files.Any(f => ignored.Contains((receipt.SourceDirectory, f.RelativePath)))) reason = GogArchiveCleanupReason.IgnoredFiles;
            else if (receipt.Files.Any(f => references.SharedForCleanup(FromDirectory(receipt.SourceDirectory, f.RelativePath), f.FileIdentity.Identity))) reason = GogArchiveCleanupReason.SharedFiles;
            else if (ReplacementConflict(ignored, references, receipt, replacement) is { } conflict) reason = conflict;
            else if (selection.GogRetention == GogInstallerRetention.KeepAll) reason = GogArchiveCleanupReason.RetentionDisabled;
            else if (receipt.Origin == GogArchiveReceiptOrigin.Adopted && selection.GogImportedCleanupConsent == null)
                reason = GogArchiveCleanupReason.ImportCleanupDisabled;
            else if (receipt.Origin == GogArchiveReceiptOrigin.Adopted && receipt.ImportCleanupConsent != selection.ConfirmedGogImportedCleanupConsent)
                reason = GogArchiveCleanupReason.AdoptedConsentRequired;
            else if (consent == null || replacement.CleanupConsent != consent || replacement.Replacement.Operation == null ||
                receipt.Cleanup is { } progress && (progress.JobId != replacement.Replacement.Operation || progress.Consent != consent || progress.Replacement != replacement.GenerationId))
                reason = GogArchiveCleanupReason.NoCurrentConsent;
            else if (rollbacks.Contains(receipt.GenerationId)) reason = GogArchiveCleanupReason.ProviderRollback;
            else if (IsSuppressed(receipt, suppressions)) reason = GogArchiveCleanupReason.OriginalDecisionProtected;
            else if (receipt.Origin != GogArchiveReceiptOrigin.Downloaded)
            {
                if (TryGetImportedCleanup(selection, overview, receipt, replacement, out var granted)) importedConsent = granted;
                else reason = GogArchiveCleanupReason.AdoptedConsentRequired;
            }
            rows.Add(new(receipt, replacement, reason == GogArchiveCleanupReason.None ? GogArchiveCleanupStatus.Pending : reason is GogArchiveCleanupReason.ArchiveChanged or GogArchiveCleanupReason.InvalidRelationship ? GogArchiveCleanupStatus.MetadataProblem : GogArchiveCleanupStatus.Protected,
                reason, bytes, replacement != null) { ImportedConsent = importedConsent });
        }
        var needed = rows.Where(r => r.IsCandidate && !r.Previous.IsFullyRemoved).Select(r => r.Replacement!.GenerationId).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].IsCandidate && needed.Contains(rows[i].Previous.GenerationId))
                rows[i] = rows[i] with { Status = GogArchiveCleanupStatus.Protected, Reason = GogArchiveCleanupReason.ReplacementInUse, CanCheck = false };
        return new(overview, rows, consent, rows.Where(r => r.IsCandidate)
            .Aggregate(0L, (sum, r) => StoreDiskSpaceHelper.SaturatingAdd(sum, r.DocumentedBytes)), TimeSpan.Zero, references) { Suppressions = suppressions?.Keys.ToHashSet() };
    }

    // Describe the retained observations without granting cleanup authority.
    // A missing edge must never be reconstructed from a version label.
    private static GogArchiveCleanupReason UnlinkedCleanupReason(GogArchivePackageReceipt receipt,
        IEnumerable<GogArchivePackageReceipt> variant)
    {
        var others = variant.Where(r => r.GenerationId != receipt.GenerationId).Take(2).ToArray();
        if (others.Length == 0) return GogArchiveCleanupReason.NoReplacement;
        if (others is not [var other]) return GogArchiveCleanupReason.UnlinkedReplacement;
        // A compacted/linked predecessor is not a potential replacement.
        if (receipt.Replaces.Contains(GogArchivePredecessor.From(other))) return GogArchiveCleanupReason.NoReplacement;
        return GogArchivePublicationVersionComparer.Compare(other.VersionLabel, receipt.VersionLabel) switch
        {
            > 0 => GogArchiveCleanupReason.UnlinkedReplacement,
            < 0 => GogArchiveCleanupReason.NoReplacement,
            _ => GogArchiveCleanupReason.UnclearVersionOrder
        };
    }

    // Called after the shared replacement, suppression and file ownership checks.
    private static bool TryGetImportedCleanup(DownloadSettings selection, GogArchiveOverview overview, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, out Guid granted)
    {
        granted = default;
        if (selection.ConfirmedGogImportedCleanupConsent is not { } consent || replacement.ImportedCleanupConsent != consent ||
            previous.ImportCleanupConsent != consent || previous.Cleanup is { } progress && progress.ImportedConsent != consent ||
            !IsVerifiedImport(previous))
            return false;
        var entry = previous.Files.Single(part => IsInstallerEntry(part.RelativePath));
        if (overview.Manifest.Assignments.FirstOrDefault(a => a.ProductId == previous.Assignment.ProductId) is not { } assignment ||
            !CanRemoveImportedPredecessor(overview, previous, replacement, assignment, new(previous.SourceDirectory, entry.RelativePath)))
            return false;
        granted = consent;
        return true;
    }

    private static bool CanRemoveImportedPredecessor(GogArchiveOverview overview, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, GogArchiveAssignment assignment, GogArchiveInstallerReference reference)
    {
        if (!IsVerifiedImport(previous) || !IsManagedPublishedGeneration(replacement) ||
            replacement.Evidence != GogArchiveReceiptEvidence.Provider ||
            !replacement.Replaces.Contains(GogArchivePredecessor.From(previous)) || !replacement.IsReplacementFor(previous) ||
            !SameBinding(assignment, previous.Assignment) || !SameBinding(assignment, replacement.Assignment))
            return false;

        var index = new GogArchiveInstallerBindingIndex(overview.Manifest);
        return index.Includes(assignment, previous.SourceDirectory, previous.Files.Select(part => part.RelativePath)) &&
            index.Includes(assignment, replacement.SourceDirectory, replacement.Files.Select(part => part.RelativePath)) &&
            (assignment.BoundInstallers.Contains(reference) || !overview.Manifest.Assignments.Any(other =>
                other.ProductId != assignment.ProductId && other.HasDirectoryScope &&
                ContainsDirectory(other.RelativePath, previous.SourceDirectory)));
    }

    private static GogArchiveCleanupReason? ReplacementConflict(HashSet<(string Directory, string File)> ignored, ArchiveFileReferences references,
        GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement)
    {
        var shared = false;
        foreach (var receipt in new[] { previous, replacement })
        foreach (var part in receipt.Files)
        {
            if (ignored.Contains((receipt.SourceDirectory, part.RelativePath)))
                return GogArchiveCleanupReason.IgnoredFiles;
            shared |= references.OutsidePair(FromDirectory(receipt.SourceDirectory, part.RelativePath),
                part.FileIdentity.Identity, previous.GenerationId, replacement.GenerationId);
        }
        return shared ? GogArchiveCleanupReason.SharedFiles : null;
    }
}
