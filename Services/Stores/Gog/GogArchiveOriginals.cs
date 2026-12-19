using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal enum GogOriginalDecisionKind { Approved = 1, Excluded, Later, Revoked, Consumed }
internal sealed record GogOriginalKey(string ProductId, GogArchiveInstallerReference Installer);
internal sealed record GogOriginalVariant(GogInstallPlatform Platform, string? Language, string? Group)
{
    internal bool IsValid => Enum.IsDefined(Platform) && (Language == null || !string.IsNullOrWhiteSpace(Language) &&
        Language == GogInstallerFingerprint.NormalizeLanguage(Language)) && (Group == null || !string.IsNullOrWhiteSpace(Group));

    internal bool IsConcrete => IsValid && Language != null && Group != null;

    internal bool Allows(GogOriginalVariant offered) => IsValid && offered.IsConcrete && offered.Respects(this);

    internal bool Respects(GogOriginalVariant evidence) => Platform == evidence.Platform &&
        (evidence.Language == null || Language == evidence.Language) && (evidence.Group == null || Group == evidence.Group);

    internal bool IsCompatibleWith(GogOriginalVariant other) => Platform == other.Platform &&
        (Language == null || other.Language == null || Language == other.Language) &&
        (Group == null || other.Group == null || Group == other.Group);
}
internal sealed record GogOriginalPart(string Name, LinuxFileSystemHelper.FileStamp Stamp, string? Sha256);
internal sealed record GogOriginalDecisionPart(string Name,
    [property: JsonPropertyName("stamp")] GogArchiveRecordedFileStamp RecordedStamp, string? Sha256)
{
    internal LinuxFileSystemHelper.FileStamp Stamp => RecordedStamp.Stamp;
    internal GogOriginalPart AsPart() => new(Name, Stamp, Sha256);
    internal static GogOriginalDecisionPart FromCurrent(GogOriginalPart part) => new(part.Name, new(part.Stamp, HasMode: true), part.Sha256);
}

internal sealed record GogOriginalDecision(GogOriginalKey Key, Guid Revision, GogOriginalDecisionKind Kind,
    string Fingerprint, string? Generation, GogOriginalVariant? Variant, ImmutableArray<GogOriginalDecisionPart> LocalParts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<Guid> DirectPlans = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<string> CompletedFiles = default)
{
    internal bool HasRecordedModes => LocalParts.All(part => part.RecordedStamp.HasMode);
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool AuthorityProtected { get; init; }
    internal bool CanAuthorize => Kind == GogOriginalDecisionKind.Approved && HasRecordedModes && !AuthorityProtected;
    internal ImmutableArray<GogOriginalPart> Parts => LocalParts.Select(part => part.AsPart()).ToImmutableArray();
}
internal sealed record GogOriginalDocument(int Schema, string ArchiveId, ImmutableArray<GogOriginalDecision> Entries, string Checksum);
internal enum GogOriginalApprovalStatus { Missing, Valid, Revoked, ReconfirmationRequired, NotApplicable, Excluded, Later }
internal enum GogOriginalProtection
{
    Metadata, ConflictingAssignment, UnsupportedFile, ManagedGeneration, CleanupStarted,
    ChangedFile, ChangedDirectory, MissingRecordedMode, MissingRecordedDirectory, UnconfirmedMount,
    MissingDirectory, IncompleteSet, UnsafeFile, IgnoredFile, SharedFile, AuxiliaryInstaller, MissingBinding
}
internal sealed record GogOriginalProtectionReason(GogOriginalProtection Kind, string? File = null);
internal sealed record GogOriginalSet(GogOriginalKey Key, string Title, string? Version, GogInstallPlatform Platform,
    string? Generation, string Fingerprint, ImmutableArray<GogOriginalPart> Parts, GogOriginalProtectionReason? Protection,
    GogOriginalVariant? ProvenVariant, GogOriginalDecision? Decision,
    string? BaseProductId = null, string? FileSystem = null, bool MatchesHistoricalFingerprint = false)
{
    internal bool Protected => Protection != null;
    internal ImmutableArray<GogOriginalProtectionReason> AdditionalProtection { get; init; } = [];
    internal IEnumerable<GogOriginalProtectionReason> ProtectionReasons =>
        Protection is { } first ? AdditionalProtection.Prepend(first) : AdditionalProtection;
    internal GogOriginalVariant ApprovalVariant => ProvenVariant ?? new(Platform, null, null);

    private bool AppliesToVariant => Decision?.Variant is { IsValid: true } variant && variant.Platform == Platform &&
        variant.Respects(ApprovalVariant) && Decision.Generation == Generation;

    internal bool Approved => Current && Decision is { CanAuthorize: true } && AppliesToVariant &&
        (Generation != null || Parts.Length == Decision.LocalParts.Length && Parts.All(p =>
            Decision.LocalParts.Any(recorded => recorded.Name == p.Name &&
                GogArchiveManifestStore.SameCleanupStamp(recorded.Stamp, p.Stamp, FileSystem != null))));

    internal bool Current => !Protected && Decision?.Fingerprint == Fingerprint;

    internal GogOriginalApprovalStatus ApprovalStatus => Decision?.Kind switch
    {
        GogOriginalDecisionKind.Revoked => GogOriginalApprovalStatus.Revoked,
        GogOriginalDecisionKind.Excluded => GogOriginalApprovalStatus.Excluded,
        GogOriginalDecisionKind.Later => GogOriginalApprovalStatus.Later,
        GogOriginalDecisionKind.Consumed => GogOriginalApprovalStatus.NotApplicable,
        GogOriginalDecisionKind.Approved when Approved => GogOriginalApprovalStatus.Valid,
        GogOriginalDecisionKind.Approved when Decision.AuthorityProtected => GogOriginalApprovalStatus.ReconfirmationRequired,
        GogOriginalDecisionKind.Approved when !Protected && AppliesToVariant &&
            (MatchesHistoricalFingerprint || Current && !Decision.HasRecordedModes) => GogOriginalApprovalStatus.ReconfirmationRequired,
        GogOriginalDecisionKind.Approved => GogOriginalApprovalStatus.NotApplicable,
        _ => GogOriginalApprovalStatus.Missing
    };
}
internal sealed record GogOriginalSelection(GogOriginalSet Set, GogOriginalDecisionKind Kind, GogOriginalVariant? Variant = null);
