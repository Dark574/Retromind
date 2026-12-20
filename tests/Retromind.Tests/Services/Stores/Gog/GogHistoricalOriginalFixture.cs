using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

internal sealed record GogOriginalSelection(GogOriginalSet Set, GogOriginalDecisionKind Kind, GogOriginalVariant? Variant = null);

// Generate the old on-disk format for compatibility tests. Individual grants no longer exist in the application.
internal static class GogHistoricalOriginalFixture
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    internal static async Task<IReadOnlyList<GogOriginalSet>> ReadOriginalsAsync(this GogArchiveManifestStore store,
        DownloadSettings settings)
    {
        var preview = await store.PreviewReviewedCleanupAsync(settings, default).ConfigureAwait(false);
        Assert.DoesNotContain(preview.Originals, row => row.Key == null);
        return preview.OriginalSets;
    }

    internal static async Task SeedHistoricalOriginalsAsync(this GogArchiveManifestStore store, DownloadSettings settings,
        IReadOnlyList<GogOriginalSelection> choices)
    {
        var manifest = await store.LoadAsync(settings).ConfigureAwait(false);
        Assert.Equal(GogArchiveManifestStatus.Ready, manifest.Status);
        var path = Path.Combine(manifest.Root!, GogArchiveManifestStore.OriginalsFile);
        var authority = Path.Combine(manifest.Root!, GogArchiveManifestStore.OriginalAuthorityFile);
        var entries = File.Exists(path)
            ? JsonSerializer.Deserialize<GogOriginalDocument>(File.ReadAllBytes(path), Json)!.Entries.ToDictionary(e => e.Key)
            : new Dictionary<GogOriginalKey, GogOriginalDecision>();
        foreach (var choice in choices)
        {
            var set = choice.Set;
            var approved = choice.Kind == GogOriginalDecisionKind.Approved;
            var parts = set.Current && set.Decision is { HasRecordedModes: true, AuthorityProtected: false } existing
                ? existing.LocalParts : [];
            if (approved && set.Generation == null && parts.IsEmpty)
                parts = set.Parts.Select(part => new GogOriginalDecisionPart(part.Name, new(part.Stamp, HasMode: true),
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(manifest.Root!, set.Key.Installer.Directory, part.Name)))))).ToImmutableArray();
            entries[set.Key] = !approved && set.Decision is { } recorded
                ? recorded with { Revision = Guid.NewGuid(), Kind = choice.Kind, Variant = null, DirectPlans = default }
                : new(set.Key, Guid.NewGuid(), choice.Kind, set.Fingerprint, set.Generation, approved ? choice.Variant : null, parts);
        }
        var ordered = entries.Values.OrderBy(e => e.Key.ProductId, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Installer.Directory, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Installer.FileName, StringComparer.Ordinal).ToImmutableArray();
        var checksum = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { manifest.ArchiveId, Entries = ordered }, Json)));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new GogOriginalDocument(1, manifest.ArchiveId!, ordered, checksum), Json);
        if (File.Exists(authority)) File.WriteAllBytes(authority, bytes);
        File.WriteAllBytes(path, bytes);
    }
}
