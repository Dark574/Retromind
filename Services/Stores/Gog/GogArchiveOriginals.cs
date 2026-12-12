using System;
using System.Collections.Immutable;
using System.Linq;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal enum GogOriginalDecisionKind { Approved = 1, Excluded, Later, Revoked }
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
internal sealed record GogOriginalDecision(GogOriginalKey Key, Guid Revision, GogOriginalDecisionKind Kind,
    string Fingerprint, string? Generation, GogOriginalVariant? Variant, ImmutableArray<GogOriginalPart> LocalParts,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<Guid> DirectPlans = default);
internal sealed record GogOriginalDocument(int Schema, string ArchiveId, ImmutableArray<GogOriginalDecision> Entries, string Checksum);
internal enum GogOriginalProtection
{
    Metadata, ConflictingAssignment, UnsupportedFile, ManagedGeneration, CleanupStarted, ChangedReceipt,
    MissingDirectory, IncompleteSet, UnsafeFile, IgnoredFile, SharedFile, AuxiliaryInstaller, MissingBinding
}
internal sealed record GogOriginalProtectionReason(GogOriginalProtection Kind, string? File = null);
internal sealed record GogOriginalSet(GogOriginalKey Key, string Title, string? Version, GogInstallPlatform Platform,
    string? Generation, string Fingerprint, ImmutableArray<GogOriginalPart> Parts, GogOriginalProtectionReason? Protection,
    GogOriginalVariant? ProvenVariant, GogOriginalDecision? Decision,
    string? BaseProductId = null, string? FileSystem = null)
{
    internal bool Protected => Protection != null;
    internal GogOriginalVariant ApprovalVariant => ProvenVariant ?? new(Platform, null, null);

    internal bool Approved => Current && Decision?.Kind == GogOriginalDecisionKind.Approved &&
        Decision.Variant is { IsValid: true } variant && variant.Platform == Platform &&
        variant.Respects(ApprovalVariant) && Decision.Generation == Generation &&
        (Generation != null || Parts.Length == Decision.LocalParts.Length && Parts.All(p =>
            Decision.LocalParts.Any(recorded => recorded.Name == p.Name &&
                GogArchiveManifestStore.SameCleanupStamp(recorded.Stamp, p.Stamp, FileSystem != null))));

    internal bool Current => !Protected && Decision?.Fingerprint == Fingerprint;
}
internal sealed record GogOriginalSelection(GogOriginalSet Set, GogOriginalDecisionKind Kind, GogOriginalVariant? Variant = null);
