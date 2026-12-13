using System.Net;
using System.Text.Json;
using System.Web;
using Retromind.Services.Stores.Itch;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchAuthTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("retromind-itch-tests-");

    [Fact]
    public async Task OAuthUsesFreeLoopbackPortAndRejectsMismatchedStateBeforeTokenExchange()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        Uri? redirect = null;
        string? challenge = null;
        using var oauthHttp = new HttpClient(new TokenEndpoint(async request =>
        {
            Assert.Equal("https://api.itch.io/oauth/token", request.RequestUri?.AbsoluteUri);
            var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(timeout.Token));
            Assert.Equal(ItchOAuth.ClientId, fields["client_id"]);
            Assert.Equal(redirect?.AbsoluteUri, fields["redirect_uri"]);
            Assert.Equal("authorization_code", fields["grant_type"]);
            Assert.Equal("fixture-code", fields["code"]);
            Assert.Equal(challenge, ItchOAuth.BuildChallenge(fields["code_verifier"]!));
            Assert.Null(fields["client_secret"]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"fixture-token","scope":"profile:collections game:view:uploads profile:me profile:owned"}""")
            };
        }));
        var oauth = new ItchOAuth(oauthHttp, async (start, ct) =>
        {
            Assert.Equal("127.0.0.1", start.Host);
            Assert.NotEqual(0, start.Port);
            using var begin = await browser.GetAsync(start, ct);
            Assert.Equal(HttpStatusCode.SeeOther, begin.StatusCode);
            var authorization = begin.Headers.Location!;
            Assert.Equal("https://itch.io/user/oauth", authorization.GetLeftPart(UriPartial.Path));
            var query = HttpUtility.ParseQueryString(authorization.Query);
            Assert.Equal("profile:me profile:owned profile:collections game:view:uploads", query["scope"]);
            Assert.Equal("S256", query["code_challenge_method"]);
            Assert.Null(query["code_verifier"]);
            challenge = query["code_challenge"];
            redirect = new Uri(query["redirect_uri"]!);
            Assert.Equal("/callback", redirect.AbsolutePath);
            Assert.Equal(start.Port, redirect.Port);
            using var wrong = await browser.GetAsync(redirect + "?code=wrong&state=wrong", ct);
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            using var correct = await browser.GetAsync(redirect + "?code=fixture-code&state=" + query["state"], ct);
            Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
            return true;
        });
        Assert.Equal("fixture-token", await oauth.SignInAsync(timeout.Token));
    }

    [Fact]
    public async Task TokenExchangeRejectsAnExplicitGrantThatOmitsARequestedScope()
    {
        using var http = new HttpClient(new TokenEndpoint(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"access_token":"fixture-token","scope":"profile:me profile:owned game:view:uploads"}""")
        })));
        var oauth = new ItchOAuth(http, (_, _) => throw new InvalidOperationException());

        var error = await Assert.ThrowsAsync<ItchException>(() => oauth.ExchangeAsync(
            "fixture-code", "fixture-verifier", new Uri("http://127.0.0.1:34567/callback"), default));
        Assert.Equal(ItchFailure.Authorization, error.Failure);
    }

    [Theory]
    [InlineData("  Fixture Player  ", "fixture-user", "Fixture Player")]
    [InlineData("", "fixture-user", "fixture-user")]
    [InlineData(" \t ", "fixture-user", "fixture-user")]
    [InlineData(null, "fixture-user", "fixture-user")]
    [InlineData("", " ", "itch.io")]
    public async Task AccountStatusUsesTheSameNonblankNameForLoginAndOnlineOrOfflineRestore(string? displayName,
        string username, string expectedName)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        using var tokenEndpoint = new HttpClient(new TokenEndpoint(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("""{"access_token":"fixture-token"}""") })));
        var oauth = new ItchOAuth(tokenEndpoint, async (start, ct) =>
        {
            using var begin = await browser.GetAsync(start, ct);
            var authorization = HttpUtility.ParseQueryString(begin.Headers.Location!.Query);
            using var callback = await browser.GetAsync(authorization["redirect_uri"] + "?code=fixture-code&state=" + authorization["state"], ct);
            return callback.IsSuccessStatusCode;
        });
        var state = new ItchHostState(Path.Combine(_root.FullName, "host"), Path.Combine(_root.FullName, "portable"));
        var refreshedAt = "2026-10-02T00:00:00Z";
        var networkError = false;
        object ButlerProfile(string lastConnected) => new { id = 42L, lastConnected, user = new { displayName, username } };
        var provider = new ItchProvider(state, oauth, (_, _) => Task.FromResult<IItchButler>(new FakeButler((method, _, _) =>
        {
            if (method == ItchRpcMethod.UseSavedLogin && networkError)
                throw new ItchException(ItchFailure.Offline);
            return Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
            {
                ItchRpcMethod.Profiles => new { profiles = new[] { ButlerProfile("2026-10-01T00:00:00Z") } },
                ItchRpcMethod.Login or ItchRpcMethod.UseSavedLogin => new { profile = ButlerProfile(refreshedAt) },
                _ => throw new InvalidOperationException()
            }));
        })));
        var viewModel = new ItchIntegrationViewModel(provider);
        var onlineStatus = string.Format(ViewModelBase.T("Itch.Auth.Online", "Signed in as {0}."), expectedName);
        var offlineStatus = string.Format(ViewModelBase.T("Itch.Auth.OfflineAccount", "Offline · showing the saved account {0}."), expectedName);

        await viewModel.SignInCommand.ExecuteAsync(null).WaitAsync(timeout.Token);
        Assert.Equal(onlineStatus, viewModel.Status);
        await viewModel.RefreshCommand.ExecuteAsync(null).WaitAsync(timeout.Token);
        Assert.Equal(onlineStatus, viewModel.Status);

        refreshedAt = "2026-10-01T00:00:00Z";
        await viewModel.RefreshCommand.ExecuteAsync(null).WaitAsync(timeout.Token);
        Assert.Equal(offlineStatus, viewModel.Status);
        networkError = true;
        await viewModel.RefreshCommand.ExecuteAsync(null).WaitAsync(timeout.Token);
        Assert.Equal(offlineStatus, viewModel.Status);
    }

    [Fact]
    public async Task RestoresAccountDistinguishesOfflineAndForbiddenAndClearsAllPrivateStateAtLogout()
    {
        var host = Path.Combine(_root.FullName, "host");
        var portable = Path.Combine(_root.FullName, "portable");
        var state = new ItchHostState(host, portable);
        string session;
        using (var workspace = state.Open())
        {
            workspace.PrepareSession();
            session = workspace.PathToSession;
            foreach (var name in new[] { "butler.db", "butler.db-wal", "butler.db-shm" })
            {
                using var file = new FileStream(Path.Combine(session, name), new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
                file.WriteByte(42);
            }
        }
        var current = "2026-10-02T00:00:00Z";
        var denied = false;
        var disposed = 0;
        using var http = new HttpClient();
        var provider = new ItchProvider(state, new ItchOAuth(http, (_, _) => throw new InvalidOperationException()),
            (_, _) => Task.FromResult<IItchButler>(new FakeButler((method, _, _) =>
            {
                if (method == ItchRpcMethod.UseSavedLogin && denied)
                    throw new ItchException(ItchFailure.Forbidden);
                return Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
                {
                    ItchRpcMethod.Profiles => new { profiles = new[] { Profile("2026-10-01T00:00:00Z") } },
                    ItchRpcMethod.UseSavedLogin => new { profile = Profile(current) },
                    _ => throw new InvalidOperationException()
                }));
            }, () => disposed++)));

        Assert.Equal(ItchConnection.Online, (await provider.GetAccountAsync(default)).Connection);
        current = "2026-10-01T00:00:00Z";
        Assert.Equal(ItchConnection.Offline, (await provider.GetAccountAsync(default)).Connection);
        denied = true;
        Assert.Equal(ItchConnection.InvalidCredentials, (await provider.GetAccountAsync(default)).Connection);
        Assert.Equal(3, disposed);
        await provider.SignOutAsync(forgetPersistentToken: true);
        Assert.False(Directory.Exists(session));
        Assert.False(Directory.Exists(portable));
        Assert.Equal(ItchConnection.SignedOut, (await provider.GetAccountAsync(default)).Connection);
    }

    [Fact]
    public async Task AccountSwitchRequiresLocalLogoutBeforeStartingAnotherBrowserLogin()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        using var tokenEndpoint = new HttpClient(new TokenEndpoint(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"access_token\":\"second-fixture-token\"}") })));
        var state = new ItchHostState(Path.Combine(_root.FullName, "host"), Path.Combine(_root.FullName, "portable"));
        using (var workspace = state.Open())
            workspace.PrepareSession();
        var opened = 0;
        var oauth = new ItchOAuth(tokenEndpoint, async (start, ct) =>
        {
            opened++;
            using var begin = await browser.GetAsync(start, ct);
            var authorization = HttpUtility.ParseQueryString(begin.Headers.Location!.Query);
            using var callback = await browser.GetAsync(authorization["redirect_uri"] + "?code=second-fixture&state=" + authorization["state"], ct);
            return callback.IsSuccessStatusCode;
        });
        var provider = new ItchProvider(state, oauth, (_, _) => Task.FromResult<IItchButler>(new FakeButler((method, parameters, _) =>
        {
            if (method == ItchRpcMethod.Profiles)
                return Task.FromResult(JsonSerializer.SerializeToElement(new { profiles = new[] { Profile("2026-10-01T00:00:00Z") } }));
            Assert.Equal(ItchRpcMethod.Login, method);
            Assert.Equal("second-fixture-token", parameters.GetProperty("apiKey").GetString());
            return Task.FromResult(JsonSerializer.SerializeToElement(new { profile = new { id = 23L } }));
        })));

        await Assert.ThrowsAsync<ItchException>(() => provider.SignInInteractiveAsync(ct: timeout.Token));
        Assert.Equal(0, opened);
        await provider.SignOutAsync(forgetPersistentToken: true, timeout.Token);
        var second = await provider.SignInInteractiveAsync(ct: timeout.Token);
        Assert.Equal("23", second.AccountId);
        Assert.Equal(1, opened);
        Assert.Equal(2, provider.AccountRevision);
    }

    [Theory]
    [InlineData("{\"Mode\":0,\"Ids\":[]}")]
    [InlineData("{\"Mode\":2,\"Ids\":[61]}")]
    public async Task CatalogIgnoresLegacyCollectionPreferences(string legacyPreference)
    {
        var state = new ItchHostState(Path.Combine(_root.FullName, "host"), Path.Combine(_root.FullName, "portable"));
        using (var workspace = state.Open())
        {
            workspace.PrepareSession();
            var legacyPath = Path.Combine(Path.GetDirectoryName(workspace.PathToSession)!, "collections-42.json");
            using var file = new FileStream(legacyPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            using var writer = new StreamWriter(file);
            writer.Write(legacyPreference);
        }
        using var http = new HttpClient();
        var requested = new List<long>();
        var provider = new ItchProvider(state, new ItchOAuth(http, (_, _) => throw new InvalidOperationException()),
            (_, _) => Task.FromResult<IItchButler>(new FakeButler((method, parameters, _) =>
            {
                if (method == ItchRpcMethod.CollectionGames)
                    requested.Add(parameters.GetProperty("collectionId").GetInt64());
                return Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
                {
                    ItchRpcMethod.Profiles => new { profiles = new[] { new { id = 42L, lastConnected = "old" } } },
                    ItchRpcMethod.UseSavedLogin => new { profile = new { id = 42L, lastConnected = "new" } },
                    ItchRpcMethod.Collections => new { items = new[] { new { id = 60 }, new { id = 61 } } },
                    ItchRpcMethod.OwnedKeys or ItchRpcMethod.Bundles or ItchRpcMethod.CollectionGames => new { items = Array.Empty<object>() },
                    _ => throw new InvalidOperationException()
                }));
            })));
        await provider.GetCatalogAsync(null, default);
        Assert.Equal([60L, 61L], requested);
    }

    [Fact]
    public void RefusesPortableStorageAndLinkedOrOverlyBroadDatabaseFiles()
    {
        var portable = Path.Combine(_root.FullName, "portable");
        var inside = new ItchHostState(Path.Combine(portable, "state"), portable);
        Assert.Equal(ItchFailure.Storage, Assert.Throws<ItchException>(() => inside.Open()).Failure);
        var privateState = new ItchHostState(Path.Combine(_root.FullName, "outside"), portable);
        using var workspace = privateState.Open();
        workspace.PrepareSession();
        File.WriteAllText(workspace.Database, "synthetic");
        File.SetUnixFileMode(workspace.Database, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        Assert.Equal(ItchFailure.Storage, Assert.Throws<ItchException>(workspace.PrepareSession).Failure);
        File.Delete(workspace.Database);
        File.CreateSymbolicLink(workspace.Database, "missing");
        Assert.Throws<IOException>(workspace.PrepareSession);
    }

    private static object Profile(string lastConnected) => new
        { id = 12L, lastConnected, user = new { displayName = "Fixture" } };

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class TokenEndpoint(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
