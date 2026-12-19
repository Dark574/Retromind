using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveReceiptEvidence { Provider, Historical, LocalDownload }
internal enum GogArchiveManagement { Confirmed, HistoricalRestricted }
internal enum GogArchiveReceiptOrigin { Unspecified, Downloaded, Adopted, Restored }
internal enum GogArchivePublicationLayout { Unspecified, Flat, SeparateDirectory }

internal sealed record GogArchivePendingPublication(string DirectoryName, LinuxFileSystemHelper.EntryIdentity DirectoryIdentity,
    LinuxFileSystemHelper.FileStamp? LocalPayload = null);

internal sealed record GogArchivePredecessor(string GenerationId, string PackageRevision, string PayloadRevision)
{
    internal static GogArchivePredecessor From(GogArchivePackageReceipt receipt) =>
        new(receipt.GenerationId, receipt.PackageRevision, receipt.PayloadRevision);
}

[method: JsonConstructor]
internal sealed record GogArchiveReceiptPart(string RelativePath, long Size, string Sha256, string? ProviderMd5, long? ProviderSize,
    [property: JsonPropertyName("fileIdentity")] GogArchiveRecordedFileStamp RecordedFileIdentity)
{
    internal GogArchiveReceiptPart(string relativePath, long size, string sha256, string? providerMd5, long? providerSize,
        LinuxFileSystemHelper.FileStamp fileIdentity) :
        this(relativePath, size, sha256, providerMd5, providerSize, new GogArchiveRecordedFileStamp(fileIdentity, HasMode: true)) { }

    internal LinuxFileSystemHelper.FileStamp FileIdentity
    {
        get => RecordedFileIdentity.Stamp;
        init => RecordedFileIdentity = new(value, HasMode: true);
    }
}

internal sealed record GogArchiveInstallCleanup(Guid Operation, bool Completed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Abandoned = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SupersededBy = null)
{
    internal bool IsOpen => !Completed && !Abandoned;
}
internal sealed record GogArchiveDownloadCompletion(Guid Operation, ImmutableArray<string> Predecessors);

// Supplemental evidence from a later check. Cleanup continues to use the original file stamps.
internal sealed record GogArchiveModeObservation(DateTimeOffset ObservedUtc, string ReplacementGeneration,
    ImmutableArray<GogArchiveObservedMode> Parts);
internal sealed record GogArchiveObservedMode(string RelativePath, UnixFileMode Mode);

// Restored observations carry neither consent nor executable cleanup steps.
internal sealed record GogArchiveRemovedOriginal(GogArchiveInstallerReference Installer, int FileCount, ImmutableArray<string> Files,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<string> UncertainFiles = default)
{
    internal bool IsComplete => Files.Length == FileCount;
}

internal sealed record GogArchiveRemovalHistory(ImmutableArray<int> RemovedParts, string? Replacement,
    ImmutableArray<GogArchiveRemovedOriginal> Originals,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ManagedGeneration = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<int> UncertainParts = default);

internal sealed record GogArchivePackageReceipt(int SchemaVersion, string ArchiveId, string GenerationId,
    GogArchiveAssignment Assignment, string SourceDirectory, GogInstallPlatform Platform, string? Language,
    string? GroupId, string? VersionLabel, string PackageRevision, string PayloadRevision,
    ImmutableArray<GogArchiveReceiptPart> Files, GogArchiveReceiptEvidence Evidence, DateTimeOffset VerifiedUtc,
    GogArchiveManagement Management,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    GogArchiveReceiptOrigin Origin = GogArchiveReceiptOrigin.Unspecified,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<GogArchivePredecessor> Predecessors = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? CleanupConsent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    LinuxFileSystemHelper.EntryIdentity? SourceIdentity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogArchiveCleanupProgress? Cleanup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogArchiveInstallCleanup? InstallCleanup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogOriginalPublication? OriginalPublication = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<GogOriginalPublication> PreparedPublications = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? PreparedByInstallation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogArchiveDownloadCompletion? DownloadCompletion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogArchiveRemovalHistory? RemovalHistory = null,
    GogArchiveModeObservation? ModeObservation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    GogArchivePublicationLayout Layout = GogArchivePublicationLayout.Unspecified,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogArchivePendingPublication? Pending = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? ImportedCleanupConsent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool CleanupAuthorityRetired = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? ImportCleanupConsent = null)
{
    internal const int PreviousSchema = 2;
    internal const int CurrentSchema = 3;
    internal const int PublicationSchema = 4;
    internal const int ArchiveLifecycleSchema = 5;
    internal const string Prefix = ".retromind-gog-archive-package-";
    internal string FileName => Prefix + GenerationId + ".json";
    internal bool UsesPublicationCleanup => SchemaVersion == ArchiveLifecycleSchema;
    // Keep the historical consent as part of the exact completion proof. A neutral
    // handoff cannot turn it back into an executable deletion permission.
    internal Guid? EffectiveCleanupConsent => CleanupAuthorityRetired ? null : CleanupConsent;
    internal bool CanRetireInstallationIntent => InstallCleanup is { IsOpen: true } &&
        Cleanup == null && Pending == null && RemovalHistory == null && SourceIdentity != null &&
        Evidence == GogArchiveReceiptEvidence.Provider &&
        (OriginalPublication == null || OriginalPublication.Operation == InstallCleanup.Operation &&
            OriginalPublication.Originals.All(link => link.Progress == null && link.Reviewed == null));

    internal GogArchivePackageReceipt RetireInstallationIntent(Guid? successor = null) =>
        this with
        {
            InstallCleanup = InstallCleanup! with { Abandoned = true, SupersededBy = successor },
            CleanupAuthorityRetired = true,
            OriginalPublication = OriginalPublication == null ? null : OriginalPublication with { CleanupAuthorityRetired = true }
        };
    internal ImmutableArray<GogArchivePredecessor> Replaces => Predecessors.IsDefault ? [] : Predecessors;
    internal static bool SupportsSchema(int version) => version is PreviousSchema or CurrentSchema or PublicationSchema or ArchiveLifecycleSchema;
    internal IEnumerable<GogOriginalPublication> OriginalPublications()
    {
        if (OriginalPublication != null) yield return OriginalPublication;
        if (!PreparedPublications.IsDefault)
            foreach (var publication in PreparedPublications) yield return publication;
    }

    internal GogArchivePackageReceipt WithOriginalPublication(GogOriginalPublication publication) =>
        publication.Completion is GogOriginalCompletion.PreparedInstallation or GogOriginalCompletion.ReviewedRemoval
            ? this with { PreparedPublications = [.. PreparedPublications.Select(p => p.Operation == publication.Operation ? publication : p)] }
            : this with { OriginalPublication = publication };

    internal IEnumerable<int> RemovedPartIndices => RemovalHistory is { } history ? history.RemovedParts :
        Cleanup?.Steps.Where(step => step.State == GogArchiveCleanupStepState.Removed).Select(step => step.Index) ?? [];
    internal IEnumerable<GogArchiveReceiptPart> ActiveParts()
    {
        var removed = RemovedPartIndices.ToHashSet();
        return Files.Where((_, index) => !removed.Contains(index));
    }

    internal bool HasRemoval => Cleanup?.HasRemoval == true || RemovalHistory is { RemovedParts.IsEmpty: false }
        or { UncertainParts.IsDefaultOrEmpty: false };
    internal bool IsFullyRemoved => Cleanup?.Workspace == null && !Files.IsDefaultOrEmpty && RemovedPartIndices.Count() == Files.Length;

    internal bool IsReplacementFor(GogArchivePackageReceipt previous) =>
        Evidence == GogArchiveReceiptEvidence.Provider && previous.Evidence == GogArchiveReceiptEvidence.Provider &&
        Management == GogArchiveManagement.Confirmed && previous.Management == GogArchiveManagement.Confirmed &&
        ArchiveId == previous.ArchiveId && Assignment.ProductId == previous.Assignment.ProductId &&
        Assignment.BaseProductId == previous.Assignment.BaseProductId && Assignment.RelativePath == previous.Assignment.RelativePath &&
        Platform == previous.Platform && Language == previous.Language && GroupId is { Length: > 0 } &&
        GroupId == previous.GroupId && GenerationId != previous.GenerationId &&
        PackageRevision != previous.PackageRevision && PayloadRevision != previous.PayloadRevision &&
        !Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).Select(file => (file.RelativePath, file.Size, file.Sha256))
            .SequenceEqual(previous.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal)
                .Select(file => (file.RelativePath, file.Size, file.Sha256)));

    internal static GogArchivePackageReceipt Create(string archiveId, GogArchiveAssignment assignment,
        string source, GogArchivePackageResult package)
    {
        var historical = package.Evidence == GogArchiveEvidence.Historical;
        var variant = package.Variant;
        var metadata = variant.Files.ToDictionary(part => part.Name!, StringComparer.Ordinal);
        var files = package.Parts.Select(part =>
        {
            var stamp = part.Stamp!.Value;
            return new GogArchiveReceiptPart(part.Name, stamp.Size, part.Sha256!, metadata[part.Name].Md5,
                historical ? null : metadata[part.Name].Size, stamp);
        }).ToImmutableArray();
        var revision = historical ? package.LegacyRevision! : CurrentRevision(package.Product.Id, variant);
        var payload = new GogInstallerPayload(1, revision,
            files.Select(file => new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256)).ToArray());
        var receipt = new GogArchivePackageReceipt(CurrentSchema, archiveId, string.Empty, assignment, source,
            variant.Platform, historical ? null : variant.Language, historical ? null : variant.GroupId,
            historical ? null : variant.Version, revision, historical ? package.LegacyPayloadRevision! : payload.Revision, files,
            historical ? GogArchiveReceiptEvidence.Historical : GogArchiveReceiptEvidence.Provider, DateTimeOffset.UtcNow,
            historical ? GogArchiveManagement.HistoricalRestricted : GogArchiveManagement.Confirmed);
        return receipt with { GenerationId = receipt.ComputeGenerationId() };
    }

    internal string ComputeGenerationId() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        ArchiveId, Assignment.ProductId, Assignment.RelativePath, SourceDirectory, Platform, Language, Evidence,
        Parts = Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal)
            .Select(file => new { file.RelativePath, file.Size, file.Sha256 })
    })));

    internal static string CurrentRevision(string productId, GogArchiveVariant variant) =>
        GogInstallerArchive.GetRevision(new GogInstallerPackage(productId, variant.Platform, string.Empty, variant.Version,
            variant.Files.Select(file => new GogInstallerDownloadFile(string.Empty, file.Name!, file.Size)
            {
                Checksum = new GogDownloadChecksum(file.Size, file.Md5)
            }).ToArray()) { Language = variant.Language });

    internal bool MatchesOffer(GogArchiveProduct product, GogArchiveVariant variant) =>
        Evidence == GogArchiveReceiptEvidence.Provider && Assignment.ProductId == product.Id &&
        Platform == variant.Platform && Language == variant.Language && Files.Length == variant.Files.Count &&
        variant.Files.All(part => part.Name != null && part.Md5 != null &&
            Files.Any(file => file.RelativePath == part.Name && file.ProviderMd5 == part.Md5 &&
                (part.Size == null || part.Size == file.Size)));
}

internal enum GogArchiveReceiptProblem
{
    Damaged, UnsupportedVersion, ForeignArchive, Conflicting, Unsafe, PreviousAssignment, MissingDirectory, PublicationPending
}
internal sealed record GogArchiveReceiptIssue(string RelativePath, GogArchiveReceiptProblem Problem, string? ProductId = null,
    GogArchivePackageReceipt? Pending = null);
internal sealed record GogArchiveReceiptIndex(IReadOnlyList<GogArchivePackageReceipt> Receipts,
    IReadOnlyList<GogArchiveReceiptIssue> Issues)
{
    internal IReadOnlyDictionary<GogOriginalKey, IReadOnlyList<string>> OriginalRemovals { get; init; } =
        ImmutableDictionary<GogOriginalKey, IReadOnlyList<string>>.Empty;
}

internal enum GogArchiveAdoptionStatus
{
    Saved, AlreadyRecorded, Rejected, StaleAssignment, Changed, Busy, InvalidMetadata, Failed, Uncertain, Ignored
}
internal enum GogArchiveAdoptionIssue { None, NoMatchingOffer, ProviderMetadataUnavailable, Ambiguous, AmbiguousVariants }
internal sealed record GogArchiveVerificationOffer(GogInstallPlatform Platform, string Language, string Version, string? GroupId = null);
internal sealed record GogArchiveAdoptionItem(string ProductId, string Source, GogArchiveAdoptionStatus Status,
    GogArchivePackageReceipt? Receipt = null, long MetadataBytes = 0, GogArchiveEvidence? Evidence = null,
    GogArchiveAdoptionIssue Issue = GogArchiveAdoptionIssue.None, IReadOnlyList<GogArchivePartResult>? PartIssues = null)
{
    internal string? ProductTitle { get; init; }
    internal GogArchiveInstallerReference? LocalInstaller { get; init; }
    internal IReadOnlyList<string> LocalFiles { get; init; } = [];
    internal IReadOnlyList<GogArchiveVerificationOffer> Variants { get; init; } = [];
    internal IReadOnlyList<GogArchiveVerificationOffer> NewerOffers { get; init; } = [];
}
internal sealed record GogArchiveAdoptionResult(IReadOnlyList<GogArchiveAdoptionItem> Items,
    GogArchiveInventoryMetrics? Metrics, bool Cancelled = false, GogArchiveReadStatus? ReadStatus = null,
    GogArchiveCatalogStatus? CatalogStatus = null);
internal sealed record GogArchiveRecoveryProposal(GogArchiveAssignment Assignment, bool Conflicting);
internal sealed record GogArchiveRecoveryPlan(GogArchiveManifestSnapshot Snapshot,
    IReadOnlyList<GogArchiveRecoveryProposal> Proposals, IReadOnlyList<GogArchiveReceiptIssue> Issues);
