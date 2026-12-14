using System;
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

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _showApiKeyForm;
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSignInMethod))]
    private string? _signInMethodText;

    internal ItchIntegrationViewModel(ItchProvider? provider)
    {
        _provider = provider;
        Status = Available ? T("Itch.Auth.CheckPrompt", "Check for a saved itch.io account.") : TextFor(ItchFailure.Unavailable);
    }

    public string Title => "itch.io";
    public string SignInText => T("Itch.Auth.SignIn", "Sign in with your browser");
    public string BrowserSignInHint => T("Itch.Auth.BrowserSignInHint", "Limited account permissions. Collection import is unavailable with this sign-in method.");
    public string ChooseApiKeyText => T("Itch.Auth.ChooseApiKey", "Sign in with a personal API key");
    public string ApiKeyLabel => T("Itch.Auth.ApiKey", "Personal API key");
    public string ApiKeySettingsText => T("Itch.Auth.ApiKeySettings", "Open itch.io API key settings");
    public string ApiKeySignInText => T("Itch.Auth.ApiKeySignIn", "Sign in");
    public string ApiKeyHint => T("Itch.Auth.ApiKeyHint", "Imports the library, including collections. A personal API key grants broad access to your itch.io account.");
    public string SignOutText => T("Itch.Auth.SignOut", "Sign out locally");
    public string RefreshText => T("Itch.Auth.Check", "Check account");
    public string CancelText => T("Button.Cancel", "Cancel");
    public string RevokeText => T("Itch.Auth.Revoke", "Manage access on itch.io");
    public string RevokeHint => T("Itch.Auth.RevokeHint", "Local sign-out removes the account from this computer. To invalidate the credential on itch.io, revoke the app authorization or delete the personal API key in your itch.io account settings.");
    public bool ShowSignInMethods => Available && _connection == ItchConnection.SignedOut;
    public bool HasSignInMethod => SignInMethodText != null;

    private bool Available => _provider != null && ItchButler.IsAvailable;
    private bool CanRefresh() => Available && !IsBusy;
    private bool CanSignIn() => CanRefresh() && _connection == ItchConnection.SignedOut;
    private bool CanSignOut() => CanRefresh() && _connection != ItchConnection.SignedOut;
    private bool CanCancel() => IsBusy;
    private bool CanSignInWithApiKey() => CanSignIn() && ShowApiKeyForm && !string.IsNullOrWhiteSpace(ApiKey);

    partial void OnIsBusyChanged(bool value)
    {
        RefreshCommand.NotifyCanExecuteChanged();
        SignInCommand.NotifyCanExecuteChanged();
        ToggleApiKeyFormCommand.NotifyCanExecuteChanged();
        SignInWithApiKeyCommand.NotifyCanExecuteChanged();
        SignOutCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    partial void OnShowApiKeyFormChanged(bool value)
    {
        if (!value)
            ApiKey = "";
        SignInWithApiKeyCommand.NotifyCanExecuteChanged();
    }

    partial void OnApiKeyChanged(string value) => SignInWithApiKeyCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private void ToggleApiKeyForm() => ShowApiKeyForm = !ShowApiKeyForm;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync(CancellationToken ct) => RunAsync(() => _provider!.GetAccountAsync(ct), ct);

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private Task SignInAsync(CancellationToken ct) => RunAsync(async () =>
    {
        ShowApiKeyForm = false;
        Status = T("Itch.Auth.Waiting", "Complete the sign-in in your browser.");
        return new ItchAccount(ItchConnection.Online, await _provider!.SignInInteractiveAsync(ct: ct), ItchSignInMethod.Browser);
    }, ct);

    [RelayCommand(CanExecute = nameof(CanSignInWithApiKey))]
    private Task SignInWithApiKeyAsync(CancellationToken ct) => RunAsync(async () =>
    {
        var key = ApiKey;
        ApiKey = "";
        Status = T("Itch.Auth.CheckingApiKey", "Checking your personal API key…");
        return new ItchAccount(ItchConnection.Online, await _provider!.SignInWithApiKeyAsync(key, ct), ItchSignInMethod.PersonalApiKey);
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
        SignInWithApiKeyCommand.Cancel();
        SignOutCommand.Cancel();
        ShowApiKeyForm = false;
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
            if (_connection != ItchConnection.SignedOut)
                ShowApiKeyForm = false;
            OnPropertyChanged(nameof(ShowSignInMethods));
            SignInMethodText = account.SignInMethod switch
            {
                ItchSignInMethod.Browser => T("Itch.Auth.MethodBrowser", "Sign-in method · Browser (OAuth)"),
                ItchSignInMethod.PersonalApiKey => T("Itch.Auth.MethodApiKey", "Sign-in method · Personal API key"),
                _ => null
            };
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
        ItchFailure.AlreadySignedIn => T("Itch.Error.AlreadySignedIn", "An itch.io account is already signed in. Sign out locally before switching accounts or sign-in methods."),
        ItchFailure.ApiKeyRejected => T("Itch.Error.ApiKeyRejected", "itch.io rejected the personal API key. Check that the key is current and was copied in full."),
        ItchFailure.InvalidCredentials or ItchFailure.Forbidden => T("Itch.Error.Credentials", "itch.io rejected the saved credentials. Sign out locally, then sign in again."),
        ItchFailure.CollectionsDenied => T("Itch.Collections.Denied", "itch.io denied this session access to some collection contents."),
        ItchFailure.Offline => T("Itch.Error.Offline", "itch.io is currently unreachable."),
        ItchFailure.Authorization => T("Itch.Error.Authorization", "The browser sign-in did not complete. Try signing in again."),
        ItchFailure.AccountChanged => T("Downloads.Reason.ItchAccountChanged", "The itch.io sign-in changed. Cancel this order and select the package again."),
        ItchFailure.TargetUnavailable => T("Downloads.Reason.ItchTargetUnavailable", "The original installation volume is unavailable or has changed."),
        ItchFailure.DownloadDenied => T("Downloads.Reason.ItchDownloadDenied", "itch.io denied access or the selected package is no longer available."),
        ItchFailure.InvalidPackage => T("Downloads.Reason.ItchInvalidPackage", "The archive has an unsupported format, is damaged, or contains no supported game executable."),
        ItchFailure.LocalSourceUnavailable => T("Downloads.Reason.ItchLocalSourceUnavailable", "The selected local archive is unavailable. Reconnect its drive or queue the installation with an accessible file."),
        ItchFailure.LocalSourceChanged => T("Downloads.Reason.ItchLocalSourceChanged", "The selected local archive changed. Select the file again and queue a new installation."),
        ItchFailure.ExternalUnsafeAddress => T("Downloads.Reason.ItchExternalUnsafeAddress", "The external download address or a redirect was rejected. Open the itch.io page or use a local archive."),
        ItchFailure.ExternalBrowserRequired => T("Downloads.Reason.ItchExternalBrowserRequired", "The external provider requires a browser or separate access. Open the itch.io page and then use the downloaded archive."),
        ItchFailure.ExternalUnsupportedArchive => T("Downloads.Reason.ItchExternalUnsupportedArchive", "The external response could not be verified as a supported archive. Open the itch.io page or use a local archive."),
        _ => T("Itch.Error.Catalog", "The itch.io operation could not be completed.")
    };
}
