using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models.Stores;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchCatalogTests
{
    private static readonly ItchCollectionPreference AllCollections = new(ItchCollectionMode.All, []);

    [Fact]
    public async Task CombinesPagedTitlesAndKeepsCollectionAndBundleEvidenceSeparate()
    {
        var calls = new List<(ItchRpcMethod Method, JsonElement Parameters)>();
        await using var butler = new FakeButler((method, parameters, _) =>
        {
            calls.Add((method, parameters));
            var secondPage = parameters.TryGetProperty("cursor", out var _);
            var collectionId = parameters.TryGetProperty("collectionId", out var collection) ? collection.GetInt64() : 0;
            return Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
            {
                ItchRpcMethod.OwnedKeys when !secondPage => new { items = new[] { Row(101) }, nextCursor = "page2" },
                ItchRpcMethod.OwnedKeys => new { items = new[] { Row(102) } },
                ItchRpcMethod.Bundles => new { items = new[] { new { bundleId = 50 } } },
                ItchRpcMethod.BundleGames => new { items = new[] { Row(102), Row(103) } },
                ItchRpcMethod.Collections when !secondPage => new { items = new[] { new { id = 60, title = "Favorites" } }, nextCursor = "collection-list-2" },
                ItchRpcMethod.Collections => new { items = new[] { new { id = 62, title = "Private backlog", @private = true } } },
                ItchRpcMethod.CollectionGames when collectionId == 60 && !secondPage => new { items = new[] { Row(101), Row(104) }, nextCursor = "collection-games-2" },
                ItchRpcMethod.CollectionGames when collectionId == 60 => new { items = new[] { Row(105, price: 0) } },
                ItchRpcMethod.CollectionGames when collectionId == 62 => new { items = new[] { Row(105, price: 0), Row(103) } },
                _ => throw new InvalidOperationException("Unexpected catalog method")
            }));
        });

        var catalog = await ItchCatalog.ReadAsync(butler, 42, offline: false, AllCollections, null, default);
        var games = catalog.Games.ToDictionary(game => game.StoreGameId);
        Assert.Equal(5, games.Count);
        Assert.Equal(StoreGameAvailability.Owned | StoreGameAvailability.InCollection, games["101"].Availability);
        Assert.Equal(StoreGameAvailability.Owned, games["102"].Availability);
        Assert.Equal(StoreGameAvailability.UnclaimedBundle | StoreGameAvailability.InCollection, games["103"].Availability);
        Assert.Equal(StoreGameAvailability.InCollection, games["104"].Availability);
        Assert.Equal(StoreGameAvailability.Free | StoreGameAvailability.InCollection, games["105"].Availability);
        Assert.Equal("Linux, Windows", games["105"].Platform);
        Assert.Equal("Short description", games["105"].Description);
        Assert.Equal("img.itch.zone", games["105"].CoverUri?.Host);
        Assert.Equal("publisher.itch.io", games["103"].StorePage?.Host);
        Assert.Equal(3, calls.Count(call => call.Parameters.TryGetProperty("cursor", out _)));
        Assert.True(calls[0].Parameters.GetProperty("fresh").GetBoolean());
        Assert.False(calls[1].Parameters.GetProperty("fresh").GetBoolean());
        Assert.All(calls, call => Assert.Equal(42, call.Parameters.GetProperty("profileId").GetInt64()));
        Assert.Collection(games["105"].Collections,
            membership => Assert.Equal(new StoreGameCollection(60, "Favorites", false), membership),
            membership => Assert.Equal(new StoreGameCollection(62, "Private backlog", true), membership));

        var imported = DesktopItchWorkflow.CreateItem(games["105"]);
        Assert.True(StoreGameIdentityHelper.TryGetIdentity(imported, out var provider, out var gameId));
        Assert.Equal(StoreProviderIds.Itch, provider);
        Assert.Equal("105", gameId);
        Assert.Empty(imported.Files);
        Assert.Equal("[60,62]", imported.CustomFields[CustomFieldKeyHelper.StoreItchCollectionIds]);
        Assert.Equal("Free, InCollection", imported.CustomFields[CustomFieldKeyHelper.StoreItchAvailability]);
        Assert.DoesNotContain("Private backlog", imported.CustomFields.Values);
        using var picker = new GogPickerDialogViewModel(catalog.Games, new HashSet<string> { "105" },
            new Dictionary<string, int>(), providerId: StoreProviderIds.Itch, providerDisplayName: "itch.io");
        Assert.DoesNotContain(picker.FilteredGames, game => game.StoreGameId == "105");
        Assert.Equal(StoreLinkChangeBlockReason.AlreadyLinked, StoreLinkChangeService.GetBlockReason(imported, StoreProviderIds.Itch));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task OnlyChosenCollectionsAreFetched(bool enabled, int expectedReads)
    {
        int listReads = 0;
        var requested = new List<long>();
        await using var butler = new FakeButler((method, parameters, _) =>
        {
            if (method == ItchRpcMethod.Collections)
                listReads++;
            if (method == ItchRpcMethod.CollectionGames)
                requested.Add(parameters.GetProperty("collectionId").GetInt64());
            return Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
            {
                ItchRpcMethod.Collections => new { items = new[] { new { id = 60 }, new { id = 61 } } },
                ItchRpcMethod.CollectionGames => new { items = new[] { Row(101, price: 0, untagged: true) } },
                _ => new { items = Array.Empty<object>() }
            }));
        });
        var preference = enabled ? new ItchCollectionPreference(ItchCollectionMode.Selected, [61, 999]) : ItchCollectionPreference.Disabled;
        var catalog = await ItchCatalog.ReadAsync(butler, 42, false, preference, null, default);
        Assert.Equal(expectedReads, listReads);
        Assert.Equal(expectedReads, requested.Count);
        Assert.All(requested, id => Assert.Equal(61, id));
        Assert.Equal(expectedReads, catalog.Games.Count);
        Assert.All(catalog.Games, title => Assert.Equal(StoreGameAvailability.Free | StoreGameAvailability.InCollection, title.Availability));
    }

    [Fact]
    public async Task LargeCollectionConsumesEveryCursorAndReportsTheButlerRefreshLimit()
    {
        var pages = 0;
        await using var butler = new FakeButler((method, parameters, _) =>
        {
            if (method == ItchRpcMethod.CollectionGames)
            {
                Assert.Equal(pages == 0, parameters.GetProperty("fresh").GetBoolean());
                if (pages > 0)
                    Assert.Equal(pages, parameters.GetProperty("cursor").GetInt32());
                var ids = Enumerable.Range(100 * pages + 1, 100);
                pages++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { items = ids.Select(id => Row(id)), nextCursor = pages < 20 ? (int?)pages : null }));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement<object>(method == ItchRpcMethod.Collections
                ? new { items = new[] { new { id = 60 } } } : new { items = Array.Empty<object>() }));
        });

        var catalog = await ItchCatalog.ReadAsync(butler, 42, false, AllCollections, null, default);
        Assert.Equal(20, pages);
        Assert.Equal(2000, catalog.Games.Count);
        Assert.True(catalog.CollectionLimitReached);
    }

    [Fact]
    public async Task ForbiddenPrivateCollectionDoesNotHideOtherCollectionsOrAssignOwnership()
    {
        await using var butler = new FakeButler((method, parameters, _) =>
        {
            if (method == ItchRpcMethod.CollectionGames && parameters.GetProperty("collectionId").GetInt64() == 60)
                throw new ItchException(ItchFailure.Forbidden);
            return Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
            {
                ItchRpcMethod.Collections => new { items = new[] { new { id = 60, @private = true }, new { id = 61, @private = false } } },
                ItchRpcMethod.CollectionGames => new { items = new[] { Row(104) } },
                _ => new { items = Array.Empty<object>() }
            }));
        });
        var catalog = await ItchCatalog.ReadAsync(butler, 42, false, AllCollections, null, default);
        Assert.True(catalog.CollectionAccessDenied);
        Assert.True(catalog.IsPartial);
        Assert.Equal(StoreGameAvailability.InCollection, Assert.Single(catalog.Games).Availability);
    }

    [Fact]
    public async Task OfflineUsesCachedPagesAndForbiddenSecondarySourceDoesNotMarkOwnership()
    {
        await using var butler = new FakeButler((method, parameters, _) =>
        {
            Assert.False(parameters.GetProperty("fresh").GetBoolean());
            if (method == ItchRpcMethod.Bundles)
                throw new ItchException(ItchFailure.Forbidden);
            return Task.FromResult(JsonSerializer.SerializeToElement<object>(method == ItchRpcMethod.OwnedKeys
                ? new { items = new[] { Row(101) } } : new { items = Array.Empty<object>() }));
        });
        var catalog = await ItchCatalog.ReadAsync(butler, 42, offline: true, AllCollections, null, default);
        Assert.True(catalog.IsOffline);
        Assert.True(catalog.IsPartial);
        Assert.Equal(StoreGameAvailability.Owned, Assert.Single(catalog.Games).Availability);
    }

    [Fact]
    public async Task FailedRefreshClosesThePreviousProcessBeforeReadingTheOfflineCache()
    {
        var root = Directory.CreateTempSubdirectory("retromind-itch-tests-");
        try
        {
            var state = new ItchHostState(Path.Combine(root.FullName, "host"), Path.Combine(root.FullName, "portable"));
            using (var workspace = state.Open())
                workspace.PrepareSession();
            using var http = new HttpClient();
            var started = 0;
            var closed = 0;
            var provider = new ItchProvider(state, new ItchOAuth(http, (_, _) => throw new InvalidOperationException()), (_, _) =>
            {
                Assert.Equal(started, closed);
                var refresh = started++ == 0;
                return Task.FromResult<IItchButler>(new FakeButler((method, parameters, _) =>
                {
                    if (method == ItchRpcMethod.OwnedKeys)
                    {
                        Assert.Equal(refresh, parameters.GetProperty("fresh").GetBoolean());
                        if (refresh)
                            throw new ItchException(ItchFailure.Offline);
                    }
                    return Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
                    {
                        ItchRpcMethod.Profiles => new { profiles = new[] { new { id = 42, lastConnected = "old" } } },
                        ItchRpcMethod.UseSavedLogin => new { profile = new { id = 42, lastConnected = "new" } },
                        ItchRpcMethod.OwnedKeys => new { items = new[] { Row(101) } },
                        _ => new { items = Array.Empty<object>() }
                    }));
                }, () => closed++));
            });

            var catalog = await provider.GetCatalogAsync(null, default);
            Assert.True(catalog.IsOffline);
            Assert.Equal("101", Assert.Single(catalog.Games).StoreGameId);
            Assert.Equal(2, started);
            Assert.Equal(2, closed);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RepeatedCursorFailsInsteadOfLoopingAndCancellationStopsBeforeTheNextRpc()
    {
        var calls = 0;
        await using var repeating = new FakeButler((_, _, _) =>
        {
            calls++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { items = new[] { Row(101) }, nextCursor = "same" }));
        });
        await Assert.ThrowsAsync<ItchException>(() => ItchCatalog.ReadAsync(repeating, 42, false, AllCollections, null, default));
        Assert.Equal(2, calls);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ItchCatalog.ReadAsync(repeating, 42, false, AllCollections, null, cts.Token));
        Assert.Equal(2, calls);
    }

    private static object Row(int id, int price = 500, bool untagged = false) => new
    {
        game = new
        {
            id, title = $"Fixture {id}", type = "default", minPrice = price, publishedAt = "2026-10-01T10:00:00Z",
            url = "https://publisher.itch.io/game", coverUrl = "https://img.itch.zone/image.png",
            shortText = "Short description", platforms = untagged ? null : new { linux = "amd64", windows = "amd64" }
        }
    };
}

internal sealed class FakeButler(Func<ItchRpcMethod, JsonElement, CancellationToken, Task<JsonElement>> call,
    Action? onDisposed = null) : IItchButler
{
    public Task<JsonElement> CallAsync(ItchRpcMethod method, object? parameters, CancellationToken ct) =>
        call(method, JsonSerializer.SerializeToElement(parameters), ct);

    public ValueTask DisposeAsync()
    {
        onDisposed?.Invoke();
        return ValueTask.CompletedTask;
    }
}
