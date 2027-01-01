using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogOAuthCallbackTests
{
    private static readonly Uri ExpectedCallback =
        new("https://embed.gog.com/on_login_success?origin=client");

    [Fact]
    public void MatchesEndpoint_AcceptsExpectedEndpointWithOAuthParameters()
    {
        var candidate = new Uri(
            "https://embed.gog.com/on_login_success?origin=client&code=abc&state=xyz");

        Assert.True(GogOAuthCallback.IsWebRedirect(ExpectedCallback));
        Assert.True(GogOAuthCallback.MatchesEndpoint(candidate, ExpectedCallback));
    }

    [Theory]
    [InlineData("http://embed.gog.com/on_login_success?origin=client&code=abc")]
    [InlineData("https://user@embed.gog.com/on_login_success?origin=client&code=abc")]
    [InlineData("https://example.com/on_login_success?origin=client&code=abc")]
    [InlineData("https://embed.gog.com/other?origin=client&code=abc")]
    [InlineData("https://embed.gog.com:8443/on_login_success?origin=client&code=abc")]
    [InlineData("https://embed.gog.com/on_login_success?code=abc")]
    public void MatchesEndpoint_RejectsDifferentEndpoint(string candidate)
    {
        Assert.False(GogOAuthCallback.MatchesEndpoint(new Uri(candidate), ExpectedCallback));
    }

    [Theory]
    [InlineData("http://embed.gog.com/on_login_success")]
    [InlineData("https://user@embed.gog.com/on_login_success")]
    [InlineData("https://example.invalid/on_login_success")]
    [InlineData("https://embed.gog.com:8443/on_login_success")]
    [InlineData("https://embed.gog.com/other")]
    public void IsWebRedirect_RejectsUntrustedTargets(string uri)
        => Assert.False(GogOAuthCallback.IsWebRedirect(new Uri(uri)));

    [Fact]
    public void ParseAcceptsSingleFragmentResponse()
    {
        var result = GogOAuthCallback.Parse(new Uri($"{ExpectedCallback}#code=sample&state=xyz"));
        Assert.Equal("sample", result.Code);
        Assert.Equal("xyz", result.State);
    }
}
