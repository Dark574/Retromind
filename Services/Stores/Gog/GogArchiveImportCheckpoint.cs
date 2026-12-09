using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveImportSource(string Account, string Archive, string Assignments);
internal sealed record GogArchiveImportPart(string? Id, long? Size, string? Name = null, bool Resolved = false);
internal sealed record GogArchiveImportGroup(GogInstallPlatform Platform, string Language, string? Id, string Version,
    GogArchiveImportPart[] Parts);
internal sealed record GogArchiveImportProduct(string Title, string? BaseProductId, string[] DlcIds,
    GogArchiveImportGroup[] Groups, DateTimeOffset FetchedAt, bool Missing = false,
    IReadOnlyDictionary<string, string>? DlcTitles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DlcLookupCompleted = false)
{
    internal static GogArchiveImportProduct From(GogInstallService.ArchiveProductMetadata metadata,
        GogArchiveImportProduct? previous = null)
    {
        var groups = metadata.Groups.Select(group => new GogArchiveImportGroup(group.Platform, group.Language, group.Id,
            group.Version, group.Parts.Select(part => new GogArchiveImportPart(part.Id, part.Size)).ToArray())).ToArray();
        if (previous != null && GogArchiveImportCheckpoint.IsFresh(previous.FetchedAt))
            for (var index = 0; index < groups.Length; index++)
            {
                var group = groups[index];
                var matching = previous.Groups.Where(old => old.Id == group.Id && old.Platform == group.Platform &&
                    old.Language == group.Language && old.Version == group.Version &&
                    old.Parts.Select(part => (part.Id, part.Size)).SequenceEqual(group.Parts.Select(part => (part.Id, part.Size))))
                    .Take(2).ToArray();
                if (matching.Length == 1)
                    groups[index] = group with { Parts = matching[0].Parts.ToArray() };
            }
        return new(metadata.Title, metadata.BaseProductId, metadata.DlcIds, groups, DateTimeOffset.UtcNow,
            DlcTitles: metadata.DlcTitles, DlcLookupCompleted: previous is { DlcLookupCompleted: true } &&
                GogArchiveImportCheckpoint.IsFresh(previous.FetchedAt));
    }
}

internal sealed class GogArchiveImportCheckpoint
{
    private const int Version = 1;
    private const int MaxBytes = 24 * 1024 * 1024;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

    public int SchemaVersion { get; init; } = Version;
    public required GogArchiveImportSource Source { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CatalogFetchedAt { get; set; }
    public Dictionary<string, string> Titles { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, GogArchiveImportProduct> Products { get; init; } = new(StringComparer.Ordinal);
    public GogArchiveImportRow[] Rows { get; set; } = [];
    public string[] PendingPaths { get; set; } = [];
    public HashSet<string> LeftOpen { get; init; } = new(FileSystemPathIdentity.Comparer);
    public bool Paused { get; set; }
    public int? BlockedStatus { get; set; }
    public string? BlockedProduct { get; set; }
    public DateTimeOffset? RetryAt { get; set; }

    internal GogArchiveImportCatalog BuildCatalog()
    {
        var parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var fresh = Products.Where(item => !item.Value.Missing && IsFresh(item.Value.FetchedAt))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        foreach (var (id, metadata) in fresh)
        {
            foreach (var child in metadata.DlcIds)
                AddParent(child, id);
            if (metadata.BaseProductId is { } parent)
                AddParent(id, parent);
        }

        var products = Titles.Select(item =>
        {
            var (id, title) = item;
            var baseId = parents.TryGetValue(id, out var matches) && matches.Count == 1 ? matches.Single() : null;
            var providerTitle = fresh.GetValueOrDefault(id)?.Title;
            if ((string.IsNullOrWhiteSpace(providerTitle) || providerTitle == $"GOG {id}") &&
                title == $"GOG {id}" && baseId != null)
                providerTitle = fresh.GetValueOrDefault(baseId)?.DlcTitles?.GetValueOrDefault(id);
            return new GogArchiveProduct(id, string.IsNullOrWhiteSpace(providerTitle) ? title : providerTitle, baseId);
        }).ToArray();
        var unnamedFamilies = products.Where(product => product.Title == $"GOG {product.Id}" && product.BaseProductId != null)
            .Select(product => product.BaseProductId!).ToHashSet(StringComparer.Ordinal);
        return new(products, parents.Where(item => item.Value.Count > 1).Select(item => item.Key).ToHashSet(StringComparer.Ordinal),
            fresh.Where(item => item.Value.DlcLookupCompleted ||
                    item.Value.DlcTitles != null && !unnamedFamilies.Contains(item.Key))
                .Select(item => item.Key).ToHashSet(StringComparer.Ordinal));

        void AddParent(string child, string parent)
        {
            if (!Titles.ContainsKey(child) || child == parent)
                return;
            if (!parents.TryGetValue(child, out var options))
                parents.Add(child, options = new(StringComparer.Ordinal));
            options.Add(parent);
        }
    }

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static GogArchiveImportCheckpoint? Load(string? path)
    {
        if (path == null)
            return null;
        try
        {
            if (LinuxFileSystemHelper.ReadEntryIdentity(path, out var links) is not { IsRegularFile: true } || links != 1)
                return null;
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > MaxBytes)
                return null;
            var state = JsonSerializer.Deserialize<GogArchiveImportCheckpoint>(stream);
            return state is { SchemaVersion: Version, Source: not null } && state.IsValid() ? state : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private bool IsValid() => CreatedAt != default && Titles != null && Products != null && Rows != null &&
        PendingPaths != null && LeftOpen != null &&
        Titles.All(item => GogInstallService.IsArchiveProductId(item.Key) && item.Value != null) &&
        Products.All(item => GogInstallService.IsArchiveProductId(item.Key) &&
            item.Value is { Title: not null, Groups: not null, DlcIds: not null } product &&
            (product.BaseProductId == null || GogInstallService.IsArchiveProductId(product.BaseProductId)) &&
            product.DlcIds.All(GogInstallService.IsArchiveProductId) &&
            (product.DlcTitles == null || product.DlcTitles.All(item => product.DlcIds.Contains(item.Key, StringComparer.Ordinal) &&
                !string.IsNullOrWhiteSpace(item.Value))) &&
            product.Groups.All(group => group is { Parts: not null, Language: not null, Version: not null } &&
                Enum.IsDefined(group.Platform) && group.Parts.All(part => part != null &&
                    (part.Name == null || (part.Name is not ("." or "..") && Path.GetFileName(part.Name) == part.Name))))) &&
        PendingPaths.All(GogArchiveManifestStore.IsRelativeDirectory) &&
        LeftOpen.All(GogArchiveManifestStore.IsRelativeDirectory);

    internal static bool IsFresh(DateTimeOffset? fetchedAt) =>
        fetchedAt is { } time && time <= DateTimeOffset.UtcNow && DateTimeOffset.UtcNow - time <= Lifetime;

    internal void Save(string? path)
    {
        if (path == null)
            return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                JsonSerializer.Serialize(stream, this);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Delete(temporary);
        }
    }

    internal static void Delete(string? path)
    {
        if (path == null)
            return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
