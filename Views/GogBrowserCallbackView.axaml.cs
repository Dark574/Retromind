using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Resources;

namespace Retromind.Views;

public partial class GogBrowserCallbackView : Window
{
    private readonly Uri? _authorizeUri;
    private readonly Uri _expectedCallbackUri;
    private CancellationToken _browserCancellation;
    private TextBox _callbackUrlBox = null!;
    private TextBlock _messageTextBlock = null!;
    private TextBlock _callbackUrlLabel = null!;
    private Button _reopenBrowserButton = null!;
    private Button _copyAuthorizationUrlButton = null!;
    private TextBlock _browserStatusTextBlock = null!;
    private TextBlock _clipboardStatusTextBlock = null!;
    private TextBlock _validationTextBlock = null!;

    public GogBrowserCallbackView()
    {
        _expectedCallbackUri = new Uri("https://embed.gog.com/on_login_success?origin=client");
        InitializeComponent();
        ApplyLocalizedText();
    }

    public GogBrowserCallbackView(Uri authorizeUri, Uri expectedCallbackUri)
        : this()
    {
        _authorizeUri = authorizeUri;
        _expectedCallbackUri = expectedCallbackUri;
        _reopenBrowserButton.IsEnabled = true;
        _copyAuthorizationUrlButton.IsEnabled = true;
    }

    public Uri? CallbackUri { get; private set; }

    public async Task<Uri?> CaptureAsync(Window owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var browserCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _browserCancellation = browserCancellation.Token;
        using var cancellationRegistration = ct.Register(() =>
            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible)
                    Close(false);
            }));

        try
        {
            var accepted = await ShowDialog<bool>(owner);
            ct.ThrowIfCancellationRequested();
            return accepted ? CallbackUri : null;
        }
        finally
        {
            await browserCancellation.CancelAsync();
        }
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _callbackUrlBox.Focus();
        await OpenBrowserAsync();
    }

    private void OnOkClick(object? sender, RoutedEventArgs e)
    {
        var validation = ValidateCallbackInput(
            _callbackUrlBox.Text,
            _expectedCallbackUri,
            out var callbackUri);

        if (validation != CallbackInputValidation.Valid)
        {
            ShowValidationMessage(validation == CallbackInputValidation.InvalidUri
                ? T("Gog.CallbackInvalidUri", "The entered value is not a valid URL.")
                : T("Gog.CallbackUnexpectedEndpoint", "The URL does not match the expected GOG callback address."));
            return;
        }

        CallbackUri = callbackUri;
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }

    private async void OnReopenBrowserClick(object? sender, RoutedEventArgs e)
    {
        await OpenBrowserAsync();
    }

    private async Task OpenBrowserAsync()
    {
        if (_authorizeUri == null)
            return;

        try
        {
            _browserStatusTextBlock.IsVisible = false;
            if (!await SystemBrowserLauncher.TryOpenQuietlyAsync(_authorizeUri, _browserCancellation) &&
                !_browserCancellation.IsCancellationRequested)
            {
                _browserStatusTextBlock.Text = T("Gog.BrowserOpenFailed", "The system browser could not be opened.");
                _browserStatusTextBlock.IsVisible = true;
            }
        }
        catch (OperationCanceledException) when (_browserCancellation.IsCancellationRequested)
        {
        }
    }

    private async void OnCopyAuthorizationUrlClick(object? sender, RoutedEventArgs e)
    {
        if (_authorizeUri == null)
            return;

        var clipboard = Clipboard;
        var copied = await CopyAuthorizationUrlAsync(_authorizeUri, clipboard == null ? null : clipboard.SetTextAsync);
        _clipboardStatusTextBlock.Text = copied
            ? T("Gog.AuthorizationUrlCopied", "Sign-in URL copied.")
            : T("Gog.AuthorizationUrlCopyFailed", "The sign-in URL could not be copied.");
        _clipboardStatusTextBlock.IsVisible = true;
    }

    internal static async Task<bool> CopyAuthorizationUrlAsync(Uri authorizeUri, Func<string, Task>? writeText)
    {
        if (writeText == null)
            return false;

        try
        {
            await writeText(authorizeUri.AbsoluteUri);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void ApplyLocalizedText()
    {
        Title = T("Gog.EmbeddedLoginTitle", "GOG sign-in");
        _messageTextBlock.Text = T(
            "Gog.BrowserFallbackHint",
            "If the browser does not open, copy the sign-in URL and open it in your browser. After signing in, copy the final URL from the address bar and paste it here.");
        _callbackUrlLabel.Text = T("Gog.CallbackUrlLabel", "Final callback URL");
        _reopenBrowserButton.Content = T("Gog.ReopenBrowser", "Reopen browser");
        _copyAuthorizationUrlButton.Content = T("Gog.CopyAuthorizationUrl", "Copy sign-in URL");
    }

    private void ShowValidationMessage(string message)
    {
        _validationTextBlock.Text = message;
        _validationTextBlock.IsVisible = true;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        _callbackUrlBox = FindRequiredControl<TextBox>("CallbackUrlBox");
        _messageTextBlock = FindRequiredControl<TextBlock>("MessageTextBlock");
        _callbackUrlLabel = FindRequiredControl<TextBlock>("CallbackUrlLabel");
        _reopenBrowserButton = FindRequiredControl<Button>("ReopenBrowserButton");
        _copyAuthorizationUrlButton = FindRequiredControl<Button>("CopyAuthorizationUrlButton");
        _browserStatusTextBlock = FindRequiredControl<TextBlock>("BrowserStatusTextBlock");
        _clipboardStatusTextBlock = FindRequiredControl<TextBlock>("ClipboardStatusTextBlock");
        _validationTextBlock = FindRequiredControl<TextBlock>("ValidationTextBlock");
    }

    private TControl FindRequiredControl<TControl>(string name)
        where TControl : Control
    {
        return this.FindControl<TControl>(name)
               ?? throw new InvalidOperationException($"Required control '{name}' was not found.");
    }

    private static string T(string key, string fallback)
    {
        var value = Strings.ResourceManager.GetString(key, Strings.Culture);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    internal static CallbackInputValidation ValidateCallbackInput(
        string? input,
        Uri expectedCallbackUri,
        out Uri? callbackUri)
    {
        callbackUri = null;
        if (string.IsNullOrWhiteSpace(input) ||
            !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var parsedCallbackUri))
        {
            return CallbackInputValidation.InvalidUri;
        }

        if (!GogAuthenticationView.IsCallbackUri(parsedCallbackUri, expectedCallbackUri))
            return CallbackInputValidation.UnexpectedEndpoint;

        callbackUri = parsedCallbackUri;
        return CallbackInputValidation.Valid;
    }

    internal enum CallbackInputValidation
    {
        Valid,
        InvalidUri,
        UnexpectedEndpoint
    }
}
