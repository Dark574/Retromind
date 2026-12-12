using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization;

namespace Retromind.Services.Stores.Gog;

// Queue snapshots contain identities and variants only. File evidence stays in the archive.
internal sealed record GogOriginalClaim(Guid Revision, string ProductId, GogOriginalVariant Variant);
internal sealed record GogOriginalScope(Guid Operation, ImmutableArray<GogOriginalClaim> Claims)
{
    internal bool IsValid => Operation != Guid.Empty && !Claims.IsDefaultOrEmpty &&
        Claims.All(c => c != null && c.Revision != Guid.Empty && GogInstallService.IsArchiveProductId(c.ProductId) &&
            c.Variant?.IsValid == true) && Claims.DistinctBy(c => c.Revision).Count() == Claims.Length;

    internal GogOriginalScope? For(string product, GogOriginalVariant variant)
    {
        var matches = Claims.Where(c => c.ProductId == product && c.Variant == variant).ToImmutableArray();
        return matches.IsEmpty ? null : this with { Claims = matches };
    }
}

internal sealed record GogOriginalReplacement(Guid Revision, GogArchiveInstallerReference Installer, string? Generation, int FileCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogArchiveCleanupProgress? Progress = null);
internal enum GogOriginalCompletion { DirectInstallation, QueuedInstallation, ArchiveOrder, QueuedDownload }
internal sealed record GogOriginalPublication(Guid Operation, GogOriginalCompletion Completion,
    ImmutableArray<GogOriginalReplacement> Originals, bool QueueCompleted = false);
