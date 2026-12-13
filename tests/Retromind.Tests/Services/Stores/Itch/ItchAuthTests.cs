using System.Net;
using System.Text.Json;
using System.Web;
using Retromind.Services.Stores.Itch;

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
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"fixture-token\"}") };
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
            Assert.Equal("profile:me profile:owned profile:collections game:view:uploads collection:view", query["scope"]);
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

    [Fact]
    public async Task CollectionPreferenceSurvivesSignOutAndIsPrivateToTheAccount()
    {
        var host = Path.Combine(_root.FullName, "host");
        var portable = Path.Combine(_root.FullName, "portable");
        var state = new ItchHostState(host, portable);
        using (var workspace = state.Open())
            workspace.PrepareSession();
        var activeId = 42L;
        using var http = new HttpClient();
        var provider = new ItchProvider(state, new ItchOAuth(http, (_, _) => throw new InvalidOperationException()),
            (_, _) => Task.FromResult<IItchButler>(new FakeButler((method, _, _) => Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
            {
                ItchRpcMethod.Profiles => new { profiles = new[] { new { id = activeId, lastConnected = "old" } } },
                ItchRpcMethod.UseSavedLogin => new { profile = new { id = activeId, lastConnected = "new" } },
                ItchRpcMethod.Collections => new { items = new[] { new { id = 61, title = "Fixture", @private = true } } },
                _ => throw new InvalidOperationException()
            })))));
        var initial = await provider.GetCollectionSettingsAsync("42", default);
        Assert.Equal(ItchCollectionMode.None, initial.Preference.Mode);
        Assert.True(Assert.Single(initial.Collections).IsPrivate);
        var preference = new ItchCollectionPreference(ItchCollectionMode.Selected, [61, 61, -1]);
        await provider.SaveCollectionPreferenceAsync("42", preference, default);
        await Assert.ThrowsAsync<ItchException>(() => provider.SaveCollectionPreferenceAsync("41", preference, default));
        await provider.SignOutAsync(forgetPersistentToken: true);

        using (var workspace = state.Open())
        {
            Assert.False(workspace.HasSession());
            workspace.PrepareSession();
        }
        activeId = 43;
        Assert.Equal(ItchCollectionMode.None, (await provider.GetCollectionSettingsAsync("43", default)).Preference.Mode);
        activeId = 42;
        var saved = await provider.GetCollectionSettingsAsync("42", default);
        Assert.Equal(ItchCollectionMode.Selected, saved.Preference.Mode);
        Assert.Equal([61L], saved.Preference.Ids);
        Assert.False(Directory.Exists(portable));
        var preferencesFile = Assert.Single(Directory.GetFiles(host, "collections-*.json", SearchOption.AllDirectories));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(preferencesFile));
        Assert.DoesNotContain("Fixture", File.ReadAllText(preferencesFile));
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
