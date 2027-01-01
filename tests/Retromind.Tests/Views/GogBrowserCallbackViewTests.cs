using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views;

namespace Retromind.Tests.Views;

public sealed class GogBrowserCallbackViewTests
{
    private static readonly Uri ExpectedCallback =
        new("https://embed.gog.com/on_login_success?origin=client");

    [Fact]
    public async Task CopyAuthorizationUrlAsync_CopiesExactAuthorizationUrlIncludingQueryEscapes()
    {
        const string expected =
            "https://auth.gog.com/auth?state=test%2Bstate&code_challenge=test%2Fvalue&redirect_uri=https%3A%2F%2Fembed.gog.com%2Fon_login_success%3Forigin%3Dclient";
        string? copiedText = null;
        var copied = await GogBrowserCallbackView.CopyAuthorizationUrlAsync(new Uri(expected), text =>
        {
            copiedText = text;
            return Task.CompletedTask;
        });

        Assert.True(copied);
        Assert.Equal(expected, copiedText);
    }

    [Fact]
    public async Task CopyAuthorizationUrlAsync_HandlesUnavailableClipboard()
    {
        var uri = new Uri("https://auth.gog.com/auth?state=test");

        Assert.False(await GogBrowserCallbackView.CopyAuthorizationUrlAsync(uri, null));
        Assert.False(await GogBrowserCallbackView.CopyAuthorizationUrlAsync(
            uri, _ => Task.FromException(new InvalidOperationException())));
    }

    [Theory]
    [InlineData("de", "Anmelde-URL kopieren")]
    [InlineData("en", "Copy sign-in URL")]
    public void CopyAuthorizationUrl_IsLocalized(string language, string expected)
    {
        var culture = CultureInfo.GetCultureInfo(language);

        Assert.Equal(expected, Strings.ResourceManager.GetString("Gog.CopyAuthorizationUrl", culture));
        Assert.False(string.IsNullOrWhiteSpace(Strings.ResourceManager.GetString("Gog.AuthorizationUrlCopied", culture)));
        Assert.False(string.IsNullOrWhiteSpace(Strings.ResourceManager.GetString("Gog.AuthorizationUrlCopyFailed", culture)));
    }

    [Fact]
    public void ValidateCallbackInput_AcceptsExpectedGogCallback()
    {
        var result = GogBrowserCallbackView.ValidateCallbackInput(
            "  https://embed.gog.com/on_login_success?origin=client&code=abc&state=xyz  ",
            ExpectedCallback,
            out var callbackUri);

        Assert.Equal(GogBrowserCallbackView.CallbackInputValidation.Valid, result);
        Assert.Equal(
            "https://embed.gog.com/on_login_success?origin=client&code=abc&state=xyz",
            callbackUri?.AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a URL")]
    public void ValidateCallbackInput_RejectsInvalidUrl(string? input)
    {
        var result = GogBrowserCallbackView.ValidateCallbackInput(
            input,
            ExpectedCallback,
            out var callbackUri);

        Assert.Equal(GogBrowserCallbackView.CallbackInputValidation.InvalidUri, result);
        Assert.Null(callbackUri);
    }

    [Theory]
    [InlineData("https://example.com/on_login_success?origin=client&code=abc")]
    [InlineData("https://embed.gog.com/on_login_success?code=abc")]
    public void ValidateCallbackInput_RejectsUnexpectedEndpoint(string input)
    {
        var result = GogBrowserCallbackView.ValidateCallbackInput(
            input,
            ExpectedCallback,
            out var callbackUri);

        Assert.Equal(GogBrowserCallbackView.CallbackInputValidation.UnexpectedEndpoint, result);
        Assert.Null(callbackUri);
    }

    [Fact]
    public Task CancelDuringDelayedLaunchAllowsFreshLoginAndIgnoresLateEvents()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            var delayed = new TaskCompletionSource<bool>();
            var starts = 0;
            var first = CreateDialog((_, _) =>
            {
                starts++;
                return delayed.Task;
            });
            var firstResult = first.CaptureAsync(windows.Owner, default);
            var reopen = first.FindControl<Button>("ReopenBrowserButton")!;
            Assert.False(reopen.IsEnabled);
            Click(reopen);
            Assert.Equal(1, starts);
            Click(first.GetVisualDescendants().OfType<Button>().Single(button => button.IsCancel));
            Assert.Null(await firstResult.WaitAsync(TimeSpan.FromSeconds(5)));

            var second = CreateDialog((_, _) =>
            {
                starts++;
                return Task.FromResult(true);
            });
            var secondResult = second.CaptureAsync(windows.Owner, default);
            delayed.SetResult(false);
            Click(reopen);
            Assert.Equal(2, starts);
            Assert.False(secondResult.IsCompleted);
            Assert.False(first.FindControl<TextBlock>("BrowserStatusTextBlock")!.IsVisible);

            var input = second.FindControl<TextBox>("CallbackUrlBox")!;
            var ok = second.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);
            input.Text = "https://example.invalid/";
            Click(ok);
            Assert.False(secondResult.IsCompleted);
            input.Text = $"{ExpectedCallback}&code=first&state=sample";
            Click(ok);
            input.Text = $"{ExpectedCallback}&code=second&state=sample";
            Click(ok);
            var result = await secondResult.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(result);
            Assert.Equal("first", System.Web.HttpUtility.ParseQueryString(result.Query)["code"]);
            Assert.Same(result, second.CallbackUri);
            Assert.Equal(2, starts);
        });
    }

    [Fact]
    public Task MissingBrowserAllowsCopyAndExplicitRetryOnly()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            var starts = 0;
            var dialog = CreateDialog((_, _) => Task.FromResult(++starts > 1));
            using var cancellation = new CancellationTokenSource();
            var result = dialog.CaptureAsync(windows.Owner, cancellation.Token);
            var failure = dialog.FindControl<TextBlock>("BrowserStatusTextBlock")!;
            Assert.True(failure.IsVisible);
            Assert.True(dialog.FindControl<Button>("CopyAuthorizationUrlButton")!.IsEnabled);
            Assert.Equal(1, starts);
            var reopen = dialog.FindControl<Button>("ReopenBrowserButton")!;
            Click(reopen);
            Assert.False(failure.IsVisible);
            Assert.Equal(2, starts);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(TimeSpan.FromSeconds(5)));
            Click(reopen);
            Assert.Equal(2, starts);
        });
    }

    private static GogBrowserCallbackView CreateDialog(Func<Uri, CancellationToken, Task<bool>> launch)
        => new(new Uri("https://auth.gog.com/auth"), ExpectedCallback, launch);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
