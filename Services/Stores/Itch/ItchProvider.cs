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
internal sealed record ItchAccount(ItchConnection Connection, StoreAccountInfo? Profile = null);
internal sealed record ItchCollectionSettings(ItchCollectionPreference Preference, IReadOnlyList<StoreGameCollection> Collections,
    bool IsOffline, bool AccessDenied = false);

internal sealed class ItchProvider(ItchHostState state, ItchOAuth oauth,
    Func<ItchHostState.Workspace, CancellationToken, Task<IItchButler>> startButler) : IStoreAuthProvider, IStoreLibraryProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _accountRevision;
    internal long AccountRevision => Interlocked.Read(ref _accountRevision);

    public string ProviderId => StoreProviderIds.Itch;
    public string DisplayName => "itch.io";
    public StoreProviderCapabilities Capabilities => StoreProviderCapabilities.Authentication | StoreProviderCapabilities.OwnedLibrary;

    internal Task<ItchAccount> GetAccountAsync(CancellationToken ct) => RunAsync(async (workspace, token) =>
    {
        if (!workspace.HasSession())
            return new ItchAccount(ItchConnection.SignedOut);
        await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
        return await ReadAccountAsync(butler, token).ConfigureAwait(false);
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
        CancellationToken ct = default) => RunAsync(async (workspace, token) =>
    {
        if (workspace.HasSession())
        {
            await using (var existing = await StartAsync(workspace, token).ConfigureAwait(false))
            {
                var result = await existing.CallAsync(ItchRpcMethod.Profiles, null, token).ConfigureAwait(false);
                if (ItchJson.Items(result, "profiles").Length != 0)
                    throw new ItchException(ItchFailure.Storage);
            }
            workspace.ClearSession();
        }

        var accessToken = await oauth.SignInAsync(token).ConfigureAwait(false);
        var committed = false;
        try
        {
            StoreAccountInfo profile;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using (var butler = await StartAsync(workspace, token).ConfigureAwait(false))
            {
                var reply = await butler.CallAsync(ItchRpcMethod.Login, new { apiKey = accessToken }, timeout.Token).ConfigureAwait(false);
                profile = MapProfile(ItchJson.Field(reply, "profile"));
                token.ThrowIfCancellationRequested();
            }
            committed = true;
            Interlocked.Increment(ref _accountRevision);
            return profile;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        finally
        {
            if (!committed)
                workspace.ClearSession();
        }
    }, ct);

    public Task SignOutAsync(bool forgetPersistentToken, CancellationToken ct = default) => forgetPersistentToken
        ? RunAsync((workspace, token) =>
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _accountRevision);
            workspace.ClearSession();
            return Task.FromResult(true);
        }, ct)
        : Task.CompletedTask;

    public async Task<IReadOnlyList<StoreGameRecord>> GetOwnedGamesAsync(CancellationToken ct = default) =>
        (await GetCatalogAsync(null, ct, includeCollections: false).ConfigureAwait(false)).Games.Where(game =>
            game.Availability.HasFlag(StoreGameAvailability.Owned)).ToArray();

    internal Task<ItchCatalogSnapshot> GetCatalogAsync(IProgress<int>? progress, CancellationToken ct, bool includeCollections = true) =>
        WithCatalogSessionAsync(null, (butler, workspace, id, offline, token) => ItchCatalog.ReadAsync(butler, id, offline,
            includeCollections ? workspace.ReadCollectionPreference(id) : ItchCollectionPreference.Disabled, progress, token), ct);

    internal Task<ItchCollectionSettings> GetCollectionSettingsAsync(string accountId, CancellationToken ct) =>
        WithCatalogSessionAsync(accountId, async (butler, workspace, id, offline, token) =>
        {
            var preference = workspace.ReadCollectionPreference(id);
            try
            {
                var collections = await ItchCatalog.ReadCollectionsAsync(butler, id, offline, token).ConfigureAwait(false);
                return new ItchCollectionSettings(preference, collections, offline);
            }
            catch (ItchException ex) when (ex.Failure == ItchFailure.Forbidden)
            {
                return new ItchCollectionSettings(preference, [], offline, AccessDenied: true);
            }
        }, ct);

    internal Task SaveCollectionPreferenceAsync(string accountId, ItchCollectionPreference preference, CancellationToken ct) =>
        RunAsync(async (workspace, token) =>
        {
            if (!workspace.HasSession())
                throw new ItchException(ItchFailure.SignedOut);
            await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
            var profile = await ReadSavedProfileAsync(butler, token).ConfigureAwait(false);
            if (profile == null || MapProfile(profile.Value).AccountId != accountId)
                throw new ItchException(ItchFailure.SignedOut);
            token.ThrowIfCancellationRequested();
            workspace.SaveCollectionPreference(ItchJson.Number(profile.Value, "id"), preference);
            return true;
        }, ct);

    private Task<T> WithCatalogSessionAsync<T>(string? accountId,
        Func<IItchButler, ItchHostState.Workspace, long, bool, CancellationToken, Task<T>> read, CancellationToken ct) =>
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
                if (account.Profile == null || accountId != null && account.Profile.AccountId != accountId)
                    throw new ItchException(ItchFailure.SignedOut);
                var id = long.Parse(account.Profile.AccountId, System.Globalization.CultureInfo.InvariantCulture);
                if (account.Connection == ItchConnection.Online)
                    fallbackProfileId = id;
                return await read(butler, workspace, id, account.Connection == ItchConnection.Offline, token)
                    .ConfigureAwait(false);
            }
            catch (ItchException ex) when (ex.Failure == ItchFailure.Offline && fallbackProfileId > 0)
            {
                // A failed refresh can leave an outstanding reply. Reopen the private cache on a fresh pipe.
                await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
                return await read(butler, workspace, fallbackProfileId, true, token).ConfigureAwait(false);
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
        return new StoreAccountInfo(id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ItchJson.Text(user, "displayName") ?? ItchJson.Text(user, "username"), null);
    }
}
