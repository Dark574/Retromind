using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models.Stores;
using Retromind.Services.Stores.Abstractions;

namespace Retromind.Services.Stores.Itch;

internal enum ItchConnection { SignedOut, Online, Offline, InvalidCredentials }
internal enum ItchSignInMethod { Browser, PersonalApiKey }
internal sealed record ItchAccount(ItchConnection Connection, StoreAccountInfo? Profile = null, ItchSignInMethod? SignInMethod = null);

internal sealed partial class ItchProvider(ItchHostState state, ItchOAuth oauth,
    Func<ItchHostState.Workspace, CancellationToken, Task<IItchButler>> startButler,
    ItchPackageTransfer? packageTransfer = null) : IStoreAuthProvider, IStoreLibraryProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _accountRevision;
    internal long AccountRevision => Interlocked.Read(ref _accountRevision);
    internal string? ArchiveAccountContext => state.ArchiveAccountContext();
    internal event Action? AccountChanged;

    public string ProviderId => StoreProviderIds.Itch;
    public string DisplayName => "itch.io";
    public StoreProviderCapabilities Capabilities => StoreProviderCapabilities.Authentication | StoreProviderCapabilities.OwnedLibrary;

    internal Task<ItchAccount> GetAccountAsync(CancellationToken ct) => RunAsync(async (workspace, token) =>
    {
        if (!workspace.HasSession())
            return new ItchAccount(ItchConnection.SignedOut);
        await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
        var account = await ReadAccountAsync(butler, token).ConfigureAwait(false);
        return account.Profile == null ? account : account with { SignInMethod = workspace.ReadSignInMethod() };
    }, ct);

    public async Task<StoreAuthState> GetAuthStateAsync(CancellationToken ct = default)
    {
        var account = await GetAccountAsync(ct).ConfigureAwait(false);
        return new StoreAuthState(account.Connection is ItchConnection.Online or ItchConnection.Offline, null);
    }

    public async Task<bool> TryRefreshSessionAsync(CancellationToken ct = default) =>
        (await GetAuthStateAsync(ct).ConfigureAwait(false)).IsAuthenticated;

    public Task<StoreAccountInfo> SignInInteractiveAsync(
        Func<StoreSignInChallenge, CancellationToken, Task<StoreSignInResponse?>>? challengeResolver = null,
        CancellationToken ct = default) => SignInAsync(ItchSignInMethod.Browser, oauth.SignInAsync, ct);

    internal Task<StoreAccountInfo> SignInWithApiKeyAsync(string apiKey, CancellationToken ct)
    {
        var key = apiKey.Trim();
        if (key.Length == 0 || key.Length > 8192 || key.Any(char.IsWhiteSpace))
            throw new ItchException(ItchFailure.ApiKeyRejected);
        return SignInAsync(ItchSignInMethod.PersonalApiKey, _ => Task.FromResult(key), ct);
    }

    private Task<StoreAccountInfo> SignInAsync(ItchSignInMethod method, Func<CancellationToken, Task<string>> getCredential,
        CancellationToken ct) => RunAsync(async (workspace, token) =>
    {
        if (workspace.HasSession())
        {
            await using (var existing = await StartAsync(workspace, token).ConfigureAwait(false))
            {
                if (await ReadSavedProfileAsync(existing, token).ConfigureAwait(false) != null)
                    throw new ItchException(ItchFailure.AlreadySignedIn);
            }
            workspace.ClearSession();
        }

        var credential = await getCredential(token).ConfigureAwait(false);
        var committed = false;
        try
        {
            if (method == ItchSignInMethod.PersonalApiKey)
            {
                // Record the method before Butler can persist the new profile. Logout retires both together.
                workspace.PrepareSession();
                workspace.MarkPersonalApiKeySignIn();
            }
            StoreAccountInfo profile;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using (var butler = await StartAsync(workspace, token).ConfigureAwait(false))
            {
                var reply = await butler.CallAsync(ItchRpcMethod.Login, new { apiKey = credential }, timeout.Token).ConfigureAwait(false);
                profile = MapProfile(ItchJson.Field(reply, "profile"));
                token.ThrowIfCancellationRequested();
            }
            committed = true;
            ClearArchiveRetry();
            Interlocked.Increment(ref _accountRevision);
            AccountChanged?.Invoke();
            return profile;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        catch (ItchException ex) when (method == ItchSignInMethod.PersonalApiKey &&
                                      ex.Failure is ItchFailure.InvalidCredentials or ItchFailure.Forbidden)
        {
            throw new ItchException(ItchFailure.ApiKeyRejected);
        }
        finally
        {
            if (!committed)
                workspace.ClearSession();
        }
    }, ct);

    public async Task SignOutAsync(bool forgetPersistentToken, CancellationToken ct = default)
    {
        if (!forgetPersistentToken)
            return;

        lock (_downloadsGate)
        {
            _signingOut++;
            _activeDownload?.Cancel();
        }
        try
        {
            await RunAsync((workspace, token) =>
            {
                token.ThrowIfCancellationRequested();
                ClearArchiveRetry();
                Interlocked.Increment(ref _accountRevision);
                workspace.ClearSession();
                AccountChanged?.Invoke();
                return Task.FromResult(true);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_downloadsGate)
                _signingOut--;
        }
    }

    public async Task<IReadOnlyList<StoreGameRecord>> GetOwnedGamesAsync(CancellationToken ct = default) =>
        (await GetCatalogAsync(null, ct, includeCollections: false).ConfigureAwait(false)).Games.Where(game =>
            game.Availability.HasFlag(StoreGameAvailability.Owned)).ToArray();

    internal Task<ItchCatalogSnapshot> GetCatalogAsync(IProgress<int>? progress, CancellationToken ct) =>
        GetCatalogAsync(progress, ct, includeCollections: true);

    private Task<ItchCatalogSnapshot> GetCatalogAsync(IProgress<int>? progress, CancellationToken ct, bool includeCollections) =>
        RunAsync(async (workspace, token) =>
        {
            if (!workspace.HasSession())
                throw new ItchException(ItchFailure.SignedOut);
            long fallbackProfileId = 0;
            try
            {
                await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
                var account = await ReadAccountAsync(butler, token).ConfigureAwait(false);
                if (account.Connection == ItchConnection.InvalidCredentials)
                    throw new ItchException(ItchFailure.InvalidCredentials);
                if (account.Profile == null)
                    throw new ItchException(ItchFailure.SignedOut);
                var id = long.Parse(account.Profile.AccountId, System.Globalization.CultureInfo.InvariantCulture);
                if (account.Connection == ItchConnection.Online)
                    fallbackProfileId = id;
                return await ItchCatalog.ReadAsync(butler, id, account.Connection == ItchConnection.Offline, progress, token, includeCollections)
                    .ConfigureAwait(false);
            }
            catch (ItchException ex) when (ex.Failure == ItchFailure.Offline && fallbackProfileId > 0)
            {
                // A failed refresh can leave an outstanding reply. Reopen the private cache on a fresh pipe.
                await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
                return await ItchCatalog.ReadAsync(butler, fallbackProfileId, offline: true, progress, token, includeCollections)
                    .ConfigureAwait(false);
            }
        }, ct);

    private async Task<T> RunAsync<T>(Func<ItchHostState.Workspace, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Filesystem setup and native process start must not block an Avalonia command.
            return await Task.Run(async () =>
            {
                using var workspace = state.Open();
                workspace.FinishPendingLogout();
                return await operation(workspace, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            throw new ItchException(ItchFailure.Storage);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task<IItchButler> StartAsync(ItchHostState.Workspace workspace, CancellationToken ct)
    {
        workspace.PrepareSession();
        return startButler(workspace, ct);
    }

    private static async Task<JsonElement?> ReadSavedProfileAsync(IItchButler butler, CancellationToken ct)
    {
        var saved = ItchJson.Items(await butler.CallAsync(ItchRpcMethod.Profiles, null, ct).ConfigureAwait(false), "profiles");
        if (saved.Length == 0)
            return null;
        if (saved.Length != 1 || ItchJson.Number(saved[0], "id") <= 0)
            throw new ItchException(ItchFailure.Storage);
        return saved[0];
    }

    private static async Task<ItchAccount> ReadAccountAsync(IItchButler butler, CancellationToken ct)
    {
        if (await ReadSavedProfileAsync(butler, ct).ConfigureAwait(false) is not { } previous)
            return new ItchAccount(ItchConnection.SignedOut);
        var id = ItchJson.Number(previous, "id");
        try
        {
            var reply = await butler.CallAsync(ItchRpcMethod.UseSavedLogin, new { profileId = id }, ct).ConfigureAwait(false);
            var profile = ItchJson.Field(reply, "profile");
            // Butler updates lastConnected only after a successful online profile request.
            var connection = ItchJson.Text(profile, "lastConnected") == ItchJson.Text(previous, "lastConnected")
                ? ItchConnection.Offline : ItchConnection.Online;
            return new ItchAccount(connection, MapProfile(profile));
        }
        catch (ItchException ex) when (ex.Failure is ItchFailure.InvalidCredentials or ItchFailure.Forbidden)
        {
            return new ItchAccount(ItchConnection.InvalidCredentials, MapProfile(previous));
        }
        catch (ItchException ex) when (ex.Failure == ItchFailure.Offline)
        {
            return new ItchAccount(ItchConnection.Offline, MapProfile(previous));
        }
    }

    private static StoreAccountInfo MapProfile(JsonElement profile)
    {
        var id = ItchJson.Number(profile, "id");
        if (id <= 0)
            throw new ItchException(ItchFailure.Authorization);
        var user = ItchJson.Field(profile, "user");
        var displayName = ItchJson.Text(user, "displayName");
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = ItchJson.Text(user, "username");
        return new StoreAccountInfo(id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(), null);
    }
}
