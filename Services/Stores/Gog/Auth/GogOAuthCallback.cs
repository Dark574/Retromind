using System;
using System.Web;

namespace Retromind.Services.Stores.Gog.Auth;

internal static class GogOAuthCallback
{
    internal static bool IsWebRedirect(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        string.Equals(uri.Host, "embed.gog.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath == "/on_login_success";

    internal static bool MatchesEndpoint(Uri candidate, Uri expected)
    {
        if (!candidate.IsAbsoluteUri || !expected.IsAbsoluteUri ||
            candidate.UserInfo.Length != 0 ||
            !string.Equals(candidate.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(candidate.Host, expected.Host, StringComparison.OrdinalIgnoreCase) ||
            candidate.Port != expected.Port ||
            !string.Equals(candidate.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal))
            return false;

        var required = HttpUtility.ParseQueryString(expected.Query);
        var actual = HttpUtility.ParseQueryString(candidate.Query);
        foreach (var key in required.AllKeys)
        {
            if (string.IsNullOrEmpty(key) || actual.GetValues(key) is not [var value] ||
                !string.Equals(required[key], value, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    internal static OAuthCallbackResult Parse(Uri callback)
    {
        var query = HttpUtility.ParseQueryString(callback.Query);
        var fragment = HttpUtility.ParseQueryString(callback.Fragment.TrimStart('#'));

        // The collection indexer joins repeated values. Reject ambiguous responses before exchange.
        foreach (var key in new[] { "code", "state", "error" })
        {
            if ((query.GetValues(key)?.Length ?? 0) + (fragment.GetValues(key)?.Length ?? 0) > 1)
                throw new InvalidOperationException("GOG OAuth callback contains repeated parameters.");
        }

        if (query["error"] != null || fragment["error"] != null)
            throw new InvalidOperationException("GOG OAuth authorization failed.");

        var code = query["code"] ?? fragment["code"];
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("GOG OAuth callback did not include an authorization code.");

        var state = query["state"];
        if (query["code"] == null)
            state ??= fragment["state"];
        return new OAuthCallbackResult(code, state);
    }
}
