using System.Net;
using System.Text.Json;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogLibraryServiceTests
{
    [Fact]
    public async Task Catalog_SignOutAndAccountSwitchInvalidateCache()
    {
        using var fixture = new Fixture();
        await fixture.SignInAsync("a");
        Assert.Equal("11", Assert.Single(await fixture.Provider.GetOwnedGamesAsync()).StoreGameId);
        Assert.Equal("11", Assert.Single(await fixture.Provider.GetOwnedGamesAsync()).StoreGameId);

        await fixture.Provider.SignOutAsync(forgetPersistentToken: false);
        Assert.Empty(await fixture.Provider.GetOwnedGamesAsync());
        Assert.Equal(1, fixture.TokenRequests);

        await fixture.SignInAsync("b");
        Assert.Equal("22", Assert.Single(await fixture.Provider.GetOwnedGamesAsync()).StoreGameId);
        Assert.Equal(2, fixture.CatalogRequests);
    }

    [Fact]
    public async Task Catalog_LateAccountAResponseCannotBlockOrReplaceAccountBCache()
    {
        var aRequested = NewSignal();
        var releaseA = NewSignal();
        using var fixture = new Fixture(async (account, ct) =>
        {
            if (account == "a")
            {
                aRequested.TrySetResult();
                await releaseA.Task.WaitAsync(ct);
            }
        });
        await fixture.SignInAsync("a");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lateA = fixture.Provider.GetOwnedGamesAsync(cancellation.Token);
        await aRequested.Task.WaitAsync(cancellation.Token);
        try
        {
            await fixture.Provider.SignOutAsync(forgetPersistentToken: true, cancellation.Token);
            await fixture.SignInAsync("b");
            Assert.Equal("22", Assert.Single(await fixture.Provider.GetOwnedGamesAsync(cancellation.Token)).StoreGameId);
        }
        finally { releaseA.TrySetResult(); }

        Assert.Empty(await lateA);
        Assert.Equal("22", Assert.Single(await fixture.Provider.GetOwnedGamesAsync()).StoreGameId);
        Assert.Equal(2, fixture.CatalogRequests);
    }

    [Fact]
    public async Task Catalog_CoalescesConcurrentReadsAndSupportsSameAccountRotation()
    {
        var requested = NewSignal();
        var release = NewSignal();
        using var fixture = new Fixture(async (_, ct) =>
        {
            requested.TrySetResult();
            await release.Task.WaitAsync(ct);
        });
        await fixture.SignInAsync("a");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = fixture.Provider.GetOwnedGamesAsync(cancellation.Token);
        await requested.Task.WaitAsync(cancellation.Token);
        var second = fixture.Provider.GetOwnedGamesAsync(cancellation.Token);
        release.TrySetResult();
        foreach (var result in await Task.WhenAll(first, second))
            Assert.Equal("11", Assert.Single(result).StoreGameId);
        Assert.Equal(1, fixture.CatalogRequests);

        fixture.Clock.Advance(TimeSpan.FromSeconds(45));
        Assert.Equal("11", Assert.Single(await fixture.Provider.GetOwnedGamesAsync()).StoreGameId);
        Assert.Equal(2, fixture.TokenRequests);
        Assert.Equal(1, fixture.CatalogRequests);
    }

    [Fact]
    public async Task Catalog_FailedSessionRefreshDoesNotReturnCachedGames()
    {
        using var fixture = new Fixture();
        await fixture.SignInAsync("a");
        Assert.Single(await fixture.Provider.GetOwnedGamesAsync());

        fixture.Clock.Advance(TimeSpan.FromSeconds(45));
        fixture.FailRefresh = true;
        Assert.Empty(await fixture.Provider.GetOwnedGamesAsync());
        Assert.Equal(2, fixture.TokenRequests);
        Assert.Equal(1, fixture.CatalogRequests);
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly InMemorySecretStore _secrets = new();
        private readonly HttpClient _http;
        private readonly Func<string, CancellationToken, Task>? _delayCatalog;
        private int _catalogRequests;
        private int _tokenRequests;

        internal Fixture(Func<string, CancellationToken, Task>? delayCatalog = null)
        {
            _delayCatalog = delayCatalog;
            _http = new HttpClient(this, disposeHandler: false);
            var auth = new GogAuthService(_secrets, new GogOAuthClient(_http), new GogPkceService(),
                new RecordingErrorService(), clock: Clock);
            Provider = new GogProvider(auth, new GogLibraryService(auth, _http));
        }

        internal GogProvider Provider { get; }
        internal FixtureClock Clock { get; } = new();
        internal int CatalogRequests => _catalogRequests;
        internal int TokenRequests => _tokenRequests;
        internal bool FailRefresh { get; set; }

        internal async Task SignInAsync(string account)
        {
            await _secrets.SetAsync(new SecretKey("retromind:gog", "default"), $"fixture-{account}");
            Assert.True(await Provider.TryRefreshSessionAsync());
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                var call = Interlocked.Increment(ref _tokenRequests);
                if (FailRefresh)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var form = request.Content == null
                    ? request.RequestUri.Query
                    : await request.Content.ReadAsStringAsync(ct);
                var account = form.Contains("refresh_token=fixture-b", StringComparison.Ordinal) ? "b" : "a";
                return Json(new
                {
                    access_token = $"access-{account}-{call}", refresh_token = $"fixture-{account}", user_id = account,
                    expires_in = call == 1 ? 60 : 3600
                });
            }

            Assert.Equal("/account/getFilteredProducts", request.RequestUri.AbsolutePath);
            Interlocked.Increment(ref _catalogRequests);
            var isA = request.Headers.Authorization?.Parameter?.StartsWith("access-a-", StringComparison.Ordinal) == true;
            if (_delayCatalog != null)
                await _delayCatalog(isA ? "a" : "b", ct);
            return Json(new { totalPages = 1, products = new[] { new { id = isA ? 11 : 22, title = "Fixture" } } });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _http.Dispose();
            base.Dispose(disposing);
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    private sealed class FixtureClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan span) => _now += span;
    }
}
