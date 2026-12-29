using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Services.Stores.Gog.GogArchiveStructure;

namespace Retromind.Services.Stores.Gog;

// Checks recorded evidence only. The store verifies current files and decides whether an operation is authorized.
internal static class GogArchiveReceiptValidator
{
    internal static bool Validate(GogArchivePackageReceipt receipt, string archiveId, string relative, string name)
    {
        if (!GogArchivePackageReceipt.SupportsSchema(receipt.SchemaVersion) ||
            receipt.ArchiveId != archiveId ||
            !IsAssignment(receipt.Assignment) || receipt.Assignment.RelativePath != relative ||
            !IsRelativeDirectory(receipt.SourceDirectory) || !ContainsDirectory(relative, receipt.SourceDirectory) ||
            !ValidPublicationLayout(receipt) ||
            receipt.VerifiedUtc == default || !Enum.IsDefined(receipt.Platform) || !IsHex(receipt.PackageRevision, 64) ||
            !IsHex(receipt.PayloadRevision, 64) || !IsHex(receipt.GenerationId, 64) ||
            name != receipt.FileName || receipt.Files.IsDefaultOrEmpty || !Enum.IsDefined(receipt.Origin) ||
            receipt.Replacement is { } replacement && (replacement.Previous == null || !IsHex(replacement.Previous.GenerationId, 64) ||
                replacement.Previous.GenerationId == receipt.GenerationId || !IsHex(replacement.Previous.PackageRevision, 64) ||
                !IsHex(replacement.Previous.PayloadRevision, 64) || receipt.Origin != GogArchiveReceiptOrigin.Downloaded ||
                receipt.Evidence != GogArchiveReceiptEvidence.Provider || string.IsNullOrWhiteSpace(receipt.GroupId) || receipt.SourceIdentity == null ||
                replacement.Consent == Guid.Empty || replacement.Operation == Guid.Empty || (replacement.Consent == null) != (replacement.Operation == null) ||
                replacement.ImportedConsent == Guid.Empty || replacement.ImportedConsent != null && replacement.Consent == null ||
                receipt.Pending is { Repair: false } publication && replacement.Operation != null && publication.DirectoryName != ".incoming-" + replacement.Operation.Value.ToString("N")) ||
            receipt.ImportCleanupConsent is { } importedAt && (importedAt == Guid.Empty || receipt.Origin != GogArchiveReceiptOrigin.Adopted || receipt.Evidence != GogArchiveReceiptEvidence.Provider) ||
            receipt.SourceIdentity is { } source && (!source.IsDirectory || source.Inode == 0) || !ValidRemovalHistory(receipt))
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        if (receipt.Files.Any(file => file == null || !IsReceiptPart(file.RelativePath) || !names.Add(file.RelativePath) ||
                file.Size <= 0 || file.FileIdentity.Size != file.Size || !file.FileIdentity.Identity.IsRegularFile ||
                file.FileIdentity.Identity.Inode == 0 || !file.RecordedFileIdentity.IsValid || !IsHex(file.Sha256, 64)))
            return false;
        var validEvidence = receipt.Evidence switch
        {
            GogArchiveReceiptEvidence.Provider => !string.IsNullOrWhiteSpace(receipt.Language) && receipt.Files.All(file => IsHex(file.ProviderMd5, 32)),
            GogArchiveReceiptEvidence.LocalDownload => receipt.Files.All(file => file.ProviderMd5 == null && file.ProviderSize == null),
            GogArchiveReceiptEvidence.Historical => receipt.Language == null && receipt.GroupId == null && receipt.VersionLabel == null &&
                receipt.Files.All(file => file.ProviderMd5 == null),
            _ => false
        };
        if (!validEvidence || receipt.ComputeGenerationId() != receipt.GenerationId)
            return false;
        if (receipt.Cleanup is { } cleanup &&
            (receipt.Evidence != GogArchiveReceiptEvidence.Provider || receipt.Origin is not (GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted) ||
             cleanup.JobId == Guid.Empty || cleanup.Consent == Guid.Empty || !IsHex(cleanup.Replacement, 64) || cleanup.Replacement == receipt.GenerationId ||
             !ValidCleanupWorkspace(cleanup, receipt.Files) ||
             !Enum.IsDefined(cleanup.Block) || cleanup.Steps.IsDefault || cleanup.Steps.Length > receipt.Files.Length ||
             cleanup.Steps.Any(step => step == null || step.Index < 0 || step.Index >= receipt.Files.Length ||
                !Enum.IsDefined(step.State) || !Enum.IsDefined(step.Failure) ||
                step.ReviewedStamp is { } reviewed && (step.State != GogArchiveCleanupStepState.Pending ||
                    ((int)reviewed.Mode & ~0x0fff) != 0 || !receipt.Files[step.Index].RecordedFileIdentity.MatchesArchiveObservation(reviewed, allowMountChange: true)) ||
                step.State == GogArchiveCleanupStepState.Pending && step.ReviewedStamp == null ||
                step.Failure != GogArchiveCleanupFailure.None && step.State != GogArchiveCleanupStepState.Failed) ||
             cleanup.Steps.Select(step => step.Index).Distinct().Count() != cleanup.Steps.Length || cleanup.Steps.Count(step => step.State == GogArchiveCleanupStepState.Pending) > 1 ||
             cleanup.ImportedConsent == Guid.Empty || (receipt.Origin == GogArchiveReceiptOrigin.Adopted) != (cleanup.ImportedConsent != null)))
            return false;
        if (receipt.Evidence == GogArchiveReceiptEvidence.Historical)
            return true;
        if (receipt.Evidence == GogArchiveReceiptEvidence.LocalDownload)
            return new GogInstallerPayload(1, receipt.PackageRevision,
                receipt.Files.Select(file => new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256)).ToArray())
                .Revision == receipt.PayloadRevision;

        var variant = new GogArchiveVariant(receipt.Platform, receipt.Language!, receipt.GroupId, receipt.VersionLabel ?? string.Empty,
            receipt.Files.Select(file => new GogArchiveFileMetadata(null, file.RelativePath, file.ProviderSize, file.ProviderMd5)).ToArray());
        var payload = new GogInstallerPayload(1, receipt.PackageRevision,
            receipt.Files.Select(file => new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256)).ToArray());
        return GogArchivePackageReceipt.CurrentRevision(receipt.Assignment.ProductId, variant) == receipt.PackageRevision &&
            payload.Revision == receipt.PayloadRevision;
    }

    private static bool ValidRemovalHistory(GogArchivePackageReceipt receipt)
    {
        if (receipt.RemovalHistory is not { } history)
            return true;
        if (history.RemovedParts.IsDefault) return false;
        var recorded = history.RemovedParts.Concat(history.UncertainParts.IsDefault ? [] : history.UncertainParts).ToArray();
        return receipt is { Origin: GogArchiveReceiptOrigin.Restored, Cleanup: null, Replacement: null } &&
            recorded.Length != 0 && receipt.SourceIdentity == null && IsHex(history.Replacement, 64) && history.Replacement != receipt.GenerationId &&
            (!history.ManagedGeneration || receipt.IsFullyRemoved && OwnsGenerationDirectory(receipt)) &&
            recorded.All(index => index >= 0 && index < receipt.Files.Length) && recorded.Distinct().Count() == recorded.Length;
    }

    private static bool ValidPublicationLayout(GogArchivePackageReceipt receipt)
    {
        if (receipt.Pending is { Repair: true } repair)
            return receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.SourceIdentity != null &&
                receipt.Cleanup == null && receipt.RemovalHistory == null && repair.LocalPayload == null &&
                repair.DirectoryIdentity is { IsDirectory: true, Inode: > 0 } &&
                repair.DirectoryName is { } repairName && repairName.StartsWith(".incoming-", StringComparison.Ordinal) &&
                Guid.TryParseExact(repairName.AsSpan(".incoming-".Length), "N", out _) &&
                (receipt.Layout == GogArchivePublicationLayout.InPlace
                    ? receipt.Origin != GogArchiveReceiptOrigin.Downloaded
                    : receipt.Origin is GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Restored && IsPublishedGenerationPath(receipt));
        if (receipt.Layout == GogArchivePublicationLayout.InPlace)
            return receipt.Pending == null && receipt.Origin != GogArchiveReceiptOrigin.Downloaded;
        if (receipt.Origin is not (GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Restored) ||
            receipt.Origin == GogArchiveReceiptOrigin.Downloaded && receipt.SourceIdentity == null || !IsPublishedGenerationPath(receipt))
            return false;
        return receipt.Pending is not { } pending ||
            receipt is { Origin: GogArchiveReceiptOrigin.Downloaded, Cleanup: null, RemovalHistory: null, SourceIdentity: not null } &&
            pending.DirectoryIdentity is { IsDirectory: true, Inode: > 0 } && pending.DirectoryName is { } name &&
            name.StartsWith(".incoming-", StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(".incoming-".Length), "N", out _) &&
            (receipt.Evidence == GogArchiveReceiptEvidence.LocalDownload
                ? pending.LocalPayload is { Size: > 0, Identity.IsRegularFile: true, Identity.Inode: > 0 } : pending.LocalPayload == null) &&
            (receipt.Layout == GogArchivePublicationLayout.Flat || receipt.SourceIdentity == pending.DirectoryIdentity);
    }

    private static bool ValidCleanupWorkspace(GogArchiveCleanupProgress state, ImmutableArray<GogArchiveReceiptPart> files)
    {
        if (state.Workspace is not { } workspace) return true;
        var progress = workspace.Progress;
        return workspace.Source.IsDirectory && progress != null && progress.Operation != Guid.Empty &&
            progress.Workspace.IsDirectory && Enum.IsDefined(progress.Phase) &&
            !progress.Parts.IsDefaultOrEmpty && progress.Parts.Length <= files.Length &&
            progress.Parts.All(part => part != null && IsReceiptPart(part.Name) && part.Original.Identity.IsRegularFile &&
                part.Original.Size > 0 && Enum.IsDefined(part.State) &&
                (part.Captured == null || part.Captured.Value.Identity.IsRegularFile) &&
                (part.State is RemovalStep.Pending or RemovalStep.Moving ? part.Captured == null : part.Captured != null) &&
                files.Any(file => file.RelativePath == part.Name)) &&
            progress.Parts.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Count() == progress.Parts.Length;
    }
}
