using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Retromind.Helpers;
using Retromind.Resources;

namespace Retromind.Services.Stores.Itch;

internal sealed class ItchOAuth(HttpClient http, Func<Uri, CancellationToken, Task<bool>> openBrowser)
{
    internal const string ClientId = "01f07a392f3b05aa355d28d29ee9c61d";
    internal const string Scope = "profile:me profile:owned profile:collections game:view:uploads";
    internal const string CallbackPath = "/callback";
    internal static readonly Uri RevocationSettings = new("https://itch.io/user/settings/api-keys");
    private static readonly Uri TokenUri = new("https://api.itch.io/oauth/token");

    internal async Task<string> SignInAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            var origin = new Uri($"http://127.0.0.1:{endpoint.Port}/");
            var redirect = new Uri(origin, CallbackPath);
            var startUri = new Uri(origin, "/start/" + NewNonce());
            var verifier = NewNonce();
            var state = NewNonce();
            var challenge = BuildChallenge(verifier);
            var authorization = new Uri("https://itch.io/user/oauth?" + Encode(
                ("client_id", ClientId), ("scope", Scope), ("response_type", "code"),
                ("redirect_uri", redirect.AbsoluteUri), ("state", state),
                ("code_challenge", challenge), ("code_challenge_method", "S256")));

            var open = openBrowser(startUri, token);
            var callback = ReceiveCodeAsync(listener, startUri, authorization, state, token);
            try
            {
                // Some system browser helpers wait for their browser. The callback remains independent.
                if (await Task.WhenAny(open, callback).ConfigureAwait(false) == open &&
                    !await open.ConfigureAwait(false))
                    throw new ItchException(ItchFailure.Authorization);
                var code = await callback.ConfigureAwait(false);
                return await ExchangeAsync(code, verifier, redirect, token).ConfigureAwait(false);
            }
            finally
            {
                await timeout.CancelAsync().ConfigureAwait(false);
                try { await callback.ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or ItchException or SocketException) { }
                try { await open.ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or ItchException) { }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Authorization);
        }
        catch (SocketException)
        {
            throw new ItchException(ItchFailure.Authorization);
        }
    }

    internal async Task<string> ExchangeAsync(string code, string verifier, Uri redirect, CancellationToken ct)
    {
        using var body = new FormUrlEncodedContent(new System.Collections.Generic.Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirect.AbsoluteUri,
            ["client_id"] = ClientId
        });
        try
        {
            using var reply = await http.PostAsync(TokenUri, body, ct).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode)
                throw new ItchException((int)reply.StatusCode >= 500 ? ItchFailure.Offline : ItchFailure.Authorization);
            using var data = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var accessToken = ItchJson.Text(data.RootElement, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 8192)
                throw new ItchException(ItchFailure.Authorization);
            // The token response can omit scope when it matches the request.
            var scope = ItchJson.Field(data.RootElement, "scope");
            if (scope.ValueKind != JsonValueKind.Undefined &&
                (scope.ValueKind != JsonValueKind.String ||
                 Scope.Split(' ').Except(scope.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal).Any()))
                throw new ItchException(ItchFailure.Authorization);
            return accessToken;
        }
        catch (HttpRequestException)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        catch (JsonException)
        {
            throw new ItchException(ItchFailure.Authorization);
        }
    }

    private static async Task<string> ReceiveCodeAsync(TcpListener listener, Uri startUri, Uri authorization, string state,
        CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            var connectionToken = requestTimeout.Token;
            using var stream = client.GetStream();
            try
            {
                var target = await ReadTargetAsync(stream, startUri.Authority, connectionToken).ConfigureAwait(false);
                if (target == startUri.AbsolutePath)
                {
                    await RespondAsync(stream, "303 See Other", "", authorization.AbsoluteUri, connectionToken)
                        .ConfigureAwait(false);
                    continue;
                }
                if (target?.StartsWith(CallbackPath + "?", StringComparison.Ordinal) != true)
                {
                    await RespondAsync(stream, "404 Not Found", "", null, connectionToken).ConfigureAwait(false);
                    continue;
                }
                var query = HttpUtility.ParseQueryString(target[(CallbackPath.Length + 1)..]);
                if (query.GetValues("state") is not [var returned] || !CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(returned), Encoding.UTF8.GetBytes(state)))
                {
                    await RespondAsync(stream, "400 Bad Request", "", null, connectionToken).ConfigureAwait(false);
                    continue;
                }
                var error = query["error"];
                var code = query.GetValues("code");
                await RespondAsync(stream, "200 OK", string.IsNullOrEmpty(error)
                    ? Text("Itch.Browser.Return", "Return to Retromind to finish signing in.")
                    : Text("Itch.Browser.Cancelled", "Sign-in was declined. You can close this tab."), null,
                    connectionToken).ConfigureAwait(false);
                if (error == "access_denied")
                    throw new OperationCanceledException("itch.io sign-in was declined.", ct);
                if (error != null || code is not [{ Length: > 0 }])
                    throw new ItchException(ItchFailure.Authorization);
                return code[0];
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && requestTimeout.IsCancellationRequested) { }
            catch (IOException) { /* A closed or malformed browser connection does not consume the callback. */ }
        }
    }

    private static async Task<string?> ReadTargetAsync(NetworkStream stream, string authority, CancellationToken ct)
    {
        var bytes = new byte[8192];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0)
                return null;
            length += read;
            var headerEnd = bytes.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (headerEnd < 0)
                continue;
            var header = Encoding.ASCII.GetString(bytes, 0, headerEnd).Split("\r\n");
            var request = header[0].Split(' ');
            if (request is not ["GET", var target, "HTTP/1.1"] || !target.StartsWith('/') ||
                Array.FindAll(header, line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) is not [var host] ||
                !string.Equals(host[5..].Trim(), authority, StringComparison.Ordinal))
                return null;
            return target;
        }
        return null;
    }

    private static async Task RespondAsync(Stream stream, string status, string message, string? location, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>Retromind</title>" +
            "<script>history.replaceState(null, '', '/callback')</script><p>" + WebUtility.HtmlEncode(message) + "</p>");
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nCache-Control: no-store\r\n" +
            "Referrer-Policy: no-referrer\r\nContent-Type: text/html; charset=utf-8\r\n" +
            (location == null ? "" : $"Location: {location}\r\n") + $"Content-Length: {body.Length}\r\n\r\n");
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    internal static string BuildChallenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    private static string NewNonce() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Encode(params (string Name, string Value)[] parameters) => string.Join('&',
        Array.ConvertAll(parameters, entry => $"{Uri.EscapeDataString(entry.Name)}={Uri.EscapeDataString(entry.Value)}"));

    private static string Text(string key, string fallback) => Strings.ResourceManager.GetString(key, Strings.Culture) ?? fallback;
}
