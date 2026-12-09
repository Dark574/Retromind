using System.Globalization;
using Retromind.Resources;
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
}
