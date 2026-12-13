using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

public sealed partial class ItchIntegrationViewModel : ViewModelBase
{
    private readonly ItchProvider? _provider;
    private ItchConnection? _connection;
    private string? _accountId;
    private long[] _savedCollectionIds = [];

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _collectionStatus = "";
    [ObservableProperty] private bool _collectionSettingsLoaded;
    [ObservableProperty] private int _collectionModeIndex;
    [ObservableProperty] private IReadOnlyList<ItchCollectionOption> _collectionOptions = [];

    internal ItchIntegrationViewModel(ItchProvider? provider)
    {
        _provider = provider;
        Status = Available ? T("Itch.Auth.CheckPrompt", "Check for a saved itch.io account.") : TextFor(ItchFailure.Unavailable);
    }

    public string Title => "itch.io";
    public string SignInText => T("Itch.Auth.SignIn", "Sign in in your browser");
    public string SignOutText => T("Itch.Auth.SignOut", "Sign out locally");
    public string RefreshText => T("Itch.Auth.Check", "Check account");
    public string CancelText => T("Button.Cancel", "Cancel");
    public string RevokeText => T("Itch.Auth.Revoke", "Manage access on itch.io");
    public string RevokeHint => T("Itch.Auth.RevokeHint", "Local sign-out removes the account from this computer. Revoke the application's access in your itch.io account settings to invalidate its token.");
    public string CollectionsTitle => T("Itch.Collections.Title", "Collections in library import");
    public string LoadCollectionsText => T("Itch.Collections.Load", "Load collections and preferences");
    public string SaveCollectionsText => T("Itch.Collections.Save", "Save collection preferences");
    public IReadOnlyList<string> CollectionModes { get; } = [
        T("Itch.Collections.None", "Exclude collections"), T("Itch.Collections.All", "All collections"),
        T("Itch.Collections.Selected", "Selected collections")];
    public bool CanConfigureCollections => _accountId != null && _connection is ItchConnection.Online or ItchConnection.Offline;
    public bool AreCollectionSettingsEditable => !IsBusy;
    public bool ShowCollectionOptions => CollectionModeIndex == (int)ItchCollectionMode.Selected;

    private bool Available => _provider != null && ItchButler.IsAvailable;
    private bool CanRefresh() => Available && !IsBusy;
    private bool CanSignIn() => CanRefresh() && _connection == ItchConnection.SignedOut;
    private bool CanSignOut() => CanRefresh() && _connection != ItchConnection.SignedOut;
    private bool CanCancel() => IsBusy;
    private bool CanLoadCollections() => CanConfigureCollections && !IsBusy;
    private bool CanSaveCollections() => CanLoadCollections() && CollectionSettingsLoaded && CollectionModeIndex is >= 0 and <= 2;

    partial void OnIsBusyChanged(bool value)
    {
        RefreshCommand.NotifyCanExecuteChanged();
        SignInCommand.NotifyCanExecuteChanged();
        SignOutCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        LoadCollectionsCommand.NotifyCanExecuteChanged();
        SaveCollectionsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(AreCollectionSettingsEditable));
    }

    partial void OnCollectionModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowCollectionOptions));
        SaveCollectionsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync(CancellationToken ct) => RunAsync(() => _provider!.GetAccountAsync(ct), ct);

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private Task SignInAsync(CancellationToken ct) => RunAsync(async () =>
    {
        Status = T("Itch.Auth.Waiting", "Complete the sign-in in your browser.");
        return new ItchAccount(ItchConnection.Online, await _provider!.SignInInteractiveAsync(ct: ct));
    }, ct);

    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private Task SignOutAsync(CancellationToken ct) => RunAsync(async () =>
    {
        await _provider!.SignOutAsync(forgetPersistentToken: true, ct);
        return new ItchAccount(ItchConnection.SignedOut);
    }, ct);

    [RelayCommand(CanExecute = nameof(CanCancel))]
    internal void Cancel()
    {
        RefreshCommand.Cancel();
        SignInCommand.Cancel();
        SignOutCommand.Cancel();
        LoadCollectionsCommand.Cancel();
        SaveCollectionsCommand.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanLoadCollections))]
    private Task LoadCollectionsAsync(CancellationToken ct) => RunCollectionOperationAsync(async () =>
    {
        var settings = await _provider!.GetCollectionSettingsAsync(_accountId!, ct);
        _savedCollectionIds = settings.Preference.Ids;
        var selected = _savedCollectionIds.ToHashSet();
        CollectionModeIndex = (int)settings.Preference.Mode;
        CollectionOptions = settings.Collections.OrderBy(collection => collection.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(collection => new ItchCollectionOption(collection.Id, collection.IsPrivate
                ? string.Format(T("Itch.Collections.Private", "{0} (private)"), collection.Title) : collection.Title,
                selected.Contains(collection.Id))).ToArray();
        CollectionSettingsLoaded = true;
        CollectionStatus = settings.AccessDenied ? TextFor(ItchFailure.CollectionsDenied)
            : settings.IsOffline ? T("Itch.Collections.Offline", "Offline · showing saved collections.")
            : CollectionOptions.Count == 0 ? T("Itch.Collections.Empty", "This account has no collections.") : "";
    }, ct);

    [RelayCommand(CanExecute = nameof(CanSaveCollections))]
    private Task SaveCollectionsAsync(CancellationToken ct) => RunCollectionOperationAsync(async () =>
    {
        var shown = CollectionOptions.Select(collection => collection.Id).ToHashSet();
        var selected = _savedCollectionIds.Where(id => !shown.Contains(id))
            .Concat(CollectionOptions.Where(collection => collection.IsSelected).Select(collection => collection.Id)).ToArray();
        await _provider!.SaveCollectionPreferenceAsync(_accountId!,
            new ItchCollectionPreference((ItchCollectionMode)CollectionModeIndex, selected), ct);
        _savedCollectionIds = selected;
        CollectionStatus = T("Itch.Collections.Saved", "Collection preferences saved.");
    }, ct);

    private async Task RunCollectionOperationAsync(Func<Task> operation, CancellationToken ct)
    {
        IsBusy = true;
        try { await operation(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { CollectionStatus = T("Itch.Cancelled", "Operation cancelled."); }
        catch (ItchException ex) { CollectionStatus = TextFor(ex.Failure); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task OpenRevocationSettingsAsync()
    {
        if (!await SystemBrowserLauncher.TryOpenQuietlyAsync(ItchOAuth.RevocationSettings, CancellationToken.None))
            Status = T("Itch.Auth.BrowserFailed", "The browser could not be opened.");
    }

    private async Task RunAsync(Func<Task<ItchAccount>> operation, CancellationToken ct)
    {
        IsBusy = true;
        try
        {
            var account = await operation();
            _connection = account.Connection;
            var accountId = account.Profile?.AccountId;
            if (_accountId != accountId || !CanConfigureCollections)
            {
                CollectionSettingsLoaded = false;
                CollectionOptions = [];
                _savedCollectionIds = [];
                CollectionStatus = "";
            }
            _accountId = accountId;
            OnPropertyChanged(nameof(CanConfigureCollections));
            var display = account.Profile?.DisplayName ?? "itch.io";
            Status = account.Connection switch
            {
                ItchConnection.Online => string.Format(T("Itch.Auth.Online", "Signed in as {0}."), display),
                ItchConnection.Offline => string.Format(T("Itch.Auth.OfflineAccount", "Offline · showing the saved account {0}."), display),
                ItchConnection.InvalidCredentials => TextFor(ItchFailure.InvalidCredentials),
                _ => TextFor(ItchFailure.SignedOut)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status = T("Itch.Cancelled", "Operation cancelled.");
        }
        catch (ItchException ex)
        {
            Status = TextFor(ex.Failure);
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal static string TextFor(ItchFailure failure) => failure switch
    {
        ItchFailure.Unavailable => T("Itch.Error.Unavailable", "The bundled itch.io helper is unavailable."),
        ItchFailure.Storage => T("Itch.Error.Storage", "The private itch.io account data could not be safely opened or removed."),
        ItchFailure.SignedOut => T("Itch.Auth.SignedOut", "No itch.io account is signed in."),
        ItchFailure.InvalidCredentials or ItchFailure.Forbidden => T("Itch.Error.Credentials", "itch.io rejected the saved credentials. Sign out locally, then sign in again."),
        ItchFailure.CollectionsDenied => T("Itch.Collections.Denied", "itch.io denied access to some collections. If you signed in before collection import was added, sign out locally and sign in again to grant read access."),
        ItchFailure.Offline => T("Itch.Error.Offline", "itch.io is currently unreachable."),
        ItchFailure.Authorization => T("Itch.Error.Authorization", "The browser sign-in did not complete. Try signing in again."),
        _ => T("Itch.Error.Catalog", "The itch.io operation could not be completed.")
    };
}

public sealed class ItchCollectionOption(long id, string title, bool selected)
{
    internal long Id { get; } = id;
    public string Title { get; } = title;
    public bool IsSelected { get; set; } = selected;
}
