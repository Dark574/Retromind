using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models.Stores;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchCatalogSnapshot(IReadOnlyList<StoreGameRecord> Games, bool IsOffline, bool IsPartial,
    bool CollectionAccessDenied, bool CollectionLimitReached);

internal static class ItchCatalog
{
    // Butler 15.32.0 limits its upstream refresh even when the RPC cursor has been exhausted.
    private const int CollectionFetchLimit = 2000;

    internal static async Task<IReadOnlyList<StoreGameCollection>> ReadCollectionsAsync(IItchButler rpc, long profileId,
        bool offline, CancellationToken ct)
    {
        var collections = new Dictionary<long, StoreGameCollection>();
        await foreach (var item in ReadPagesAsync(rpc, ItchRpcMethod.Collections, profileId, null, !offline, ct))
        {
            var id = ItchJson.Number(item, "id");
            if (id > 0)
                collections.TryAdd(id, new StoreGameCollection(id, ItchJson.Text(item, "title") ?? id.ToString(CultureInfo.InvariantCulture),
                    ItchJson.Field(item, "private").ValueKind == JsonValueKind.True));
        }
        return collections.Values.ToArray();
    }

    internal static async Task<ItchCatalogSnapshot> ReadAsync(IItchButler rpc, long profileId, bool offline, ItchCollectionPreference preference,
        IProgress<int>? progress, CancellationToken ct)
    {
        var games = new Dictionary<long, StoreGameRecord>();
        var partial = false;
        var collectionDenied = false;
        var collectionLimitReached = false;
        await foreach (var item in ReadPagesAsync(rpc, ItchRpcMethod.OwnedKeys, profileId, null, !offline, ct))
            Add(item, StoreGameAvailability.Owned);

        try
        {
            await foreach (var bundle in ReadPagesAsync(rpc, ItchRpcMethod.Bundles, profileId, null, !offline, ct))
            {
                var id = ItchJson.Number(bundle, "bundleId");
                if (id <= 0)
                    continue;
                await foreach (var item in ReadPagesAsync(rpc, ItchRpcMethod.BundleGames, profileId, id, !offline, ct))
                    Add(item, StoreGameAvailability.UnclaimedBundle);
            }
        }
        catch (ItchException ex) when (ex.Failure == ItchFailure.Forbidden) { partial = true; }

        if (preference.Mode == ItchCollectionMode.All || preference.Mode == ItchCollectionMode.Selected && preference.Ids.Length > 0)
        {
            try
            {
                var collections = await ReadCollectionsAsync(rpc, profileId, offline, ct).ConfigureAwait(false);
                var selected = preference.Ids.ToHashSet();
                foreach (var collection in collections)
                {
                    if (preference.Mode == ItchCollectionMode.Selected && !selected.Contains(collection.Id))
                        continue;
                    try
                    {
                        var count = 0;
                        await foreach (var item in ReadPagesAsync(rpc, ItchRpcMethod.CollectionGames, profileId, collection.Id, !offline, ct))
                        {
                            Add(item, StoreGameAvailability.InCollection, collection);
                            count++;
                        }
                        collectionLimitReached |= count >= CollectionFetchLimit;
                    }
                    catch (ItchException ex) when (ex.Failure == ItchFailure.Forbidden) { collectionDenied = true; }
                }
            }
            catch (ItchException ex) when (ex.Failure == ItchFailure.Forbidden) { collectionDenied = true; }
        }

        progress?.Report(games.Count);
        return new ItchCatalogSnapshot(games.Values.ToArray(), offline, partial || collectionDenied || collectionLimitReached,
            collectionDenied, collectionLimitReached);

        void Add(JsonElement item, StoreGameAvailability source, StoreGameCollection? collection = null)
        {
            var game = ItchJson.Field(item, "game");
            var id = ItchJson.Number(game, "id");
            if (id <= 0)
                return;

            var platforms = ItchJson.Field(game, "platforms");
            var type = ItchJson.Text(game, "type");
            var tags = new List<string>(4);
            if (!string.IsNullOrEmpty(ItchJson.Text(platforms, "linux"))) tags.Add("Linux");
            if (!string.IsNullOrEmpty(ItchJson.Text(platforms, "windows"))) tags.Add("Windows");
            if (!string.IsNullOrEmpty(ItchJson.Text(platforms, "osx"))) tags.Add("macOS");
            if (type == "html") tags.Add("Web");
            games.TryGetValue(id, out var previous);
            source |= previous?.Availability ?? StoreGameAvailability.Unknown;
            // Butler omits numeric zero. A published downloadable project can be untagged (for example a ROM).
            var price = ItchJson.Number(game, "minPrice");
            if (price > 0)
                source &= ~StoreGameAvailability.Free;
            else if (price == 0 && ItchJson.Text(game, "publishedAt") != null && (type == "default" || tags.Count > 0))
                source |= StoreGameAvailability.Free;
            if (source.HasFlag(StoreGameAvailability.Owned))
                source &= ~StoreGameAvailability.UnclaimedBundle;
            var memberships = previous?.Collections ?? [];
            if (collection != null && !memberships.Any(existing => existing.Id == collection.Id))
                memberships = [.. memberships, collection];

            games[id] = new StoreGameRecord(StoreProviderIds.Itch, id.ToString(CultureInfo.InvariantCulture),
                ItchJson.Text(game, "title") ?? previous?.Title ?? "", tags.Count == 0 ? previous?.Platform : string.Join(", ", tags), null)
            {
                Description = ItchJson.Text(game, "shortText") ?? previous?.Description,
                CoverUri = ItchUri(ItchJson.Text(game, "stillCoverUrl"), cover: true) ??
                           ItchUri(ItchJson.Text(game, "coverUrl"), cover: true) ?? previous?.CoverUri,
                StorePage = ItchUri(ItchJson.Text(game, "url"), cover: false) ?? previous?.StorePage,
                Availability = source,
                Collections = memberships
            };
            if (previous == null && games.Count % 50 == 0)
                progress?.Report(games.Count);
        }
    }

    private static async IAsyncEnumerable<JsonElement> ReadPagesAsync(IItchButler rpc, ItchRpcMethod method,
        long profileId, long? sourceId, bool fresh, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var parameters = new Dictionary<string, object> { ["profileId"] = profileId, ["limit"] = 100, ["fresh"] = fresh };
        if (sourceId.HasValue)
            parameters[method == ItchRpcMethod.BundleGames ? "bundleId" : "collectionId"] = sourceId.Value;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            JsonElement page;
            try
            {
                page = await rpc.CallAsync(method, parameters, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ItchException(ItchFailure.Offline);
            }
            foreach (var item in ItchJson.Items(page, "items"))
                yield return item;

            var cursor = ItchJson.Field(page, "nextCursor");
            if (cursor.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                cursor.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(cursor.GetString()))
                yield break;
            if (!seen.Add(cursor.GetRawText()))
                throw new ItchException(ItchFailure.Catalog);
            parameters["cursor"] = cursor;
            parameters["fresh"] = false;
        }
    }

    private static Uri? ItchUri(string? address, bool cover)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port != 443 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        var host = uri.IdnHost;
        return cover ? host is "img.itch.zone" or "img.itch.io" ? uri : null
            : host == "itch.io" || host.EndsWith(".itch.io", StringComparison.Ordinal) ? uri : null;
    }
}
