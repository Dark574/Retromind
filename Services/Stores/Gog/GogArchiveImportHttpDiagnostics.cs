using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveApiEndpoint { Library, Ownership, Product, Downlink, Checksum }

internal delegate void GogArchiveResponseObserver(GogArchiveApiEndpoint endpoint, HttpRequestMessage request, HttpResponseMessage response);

internal sealed record GogArchiveHttpObservation(GogArchiveApiEndpoint Endpoint, HttpStatusCode Status,
    DateTimeOffset? RetryAt, IReadOnlyDictionary<string, string> Fields)
{
    internal GogArchiveCatalogStatus? CatalogStatus => Status switch
    {
        HttpStatusCode.TooManyRequests => GogArchiveCatalogStatus.RateLimited,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => GogArchiveCatalogStatus.AccessDenied,
        _ => null
    };
}

internal sealed class GogArchiveImportHttpDiagnostics
{
    private static readonly string[] LimitHeaders =
    [
        "RateLimit", "RateLimit-Policy", "RateLimit-Limit", "RateLimit-Remaining", "RateLimit-Reset",
        "X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset"
    ];

    private int _successful;
    private int _successfulProducts;
    private GogArchiveHttpObservation? _firstFailure;
    internal GogArchiveHttpObservation? FirstRestriction { get; private set; }

    internal void Observe(GogArchiveApiEndpoint endpoint, HttpRequestMessage request, HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            _successful++;
            if (endpoint == GogArchiveApiEndpoint.Product)
                _successfulProducts++;
            return;
        }

        if (_firstFailure == null || FirstRestriction == null &&
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var observation = Describe(endpoint, request, response, _successful, _successfulProducts);
            _firstFailure ??= observation;
            if (observation.CatalogStatus != null)
                FirstRestriction ??= observation;
        }
    }

    internal void Report(IErrorService? errorService)
    {
        if (_firstFailure == null || errorService == null)
            return;
        var correlation = Guid.NewGuid().ToString("N");
        Write("GogArchive.ImportHttpFailure", _firstFailure);
        if (FirstRestriction != null && !ReferenceEquals(_firstFailure, FirstRestriction))
            Write("GogArchive.ImportHttpInterrupted", FirstRestriction);

        void Write(string code, GogArchiveHttpObservation observation)
        {
            try
            {
                errorService.Report(new ErrorReport(code, ErrorSeverity.Warning, nameof(GogArchiveInventory),
                    "A GOG metadata request in the archive import preview did not succeed.",
                    CorrelationId: correlation, Context: observation.Fields));
            }
            catch (Exception)
            {
                // Optional diagnostic output must not discard the preview.
            }
        }
    }

    internal static GogArchiveHttpObservation Describe(GogArchiveApiEndpoint endpoint, HttpRequestMessage request,
        HttpResponseMessage response, int successfulBefore, int successfulProductsBefore)
    {
        var headers = response.Headers;
        var retry = headers.RetryAfter;
        var now = DateTimeOffset.UtcNow;
        var retryAt = retry?.Delta is { } delta && delta <= DateTimeOffset.MaxValue - now ? now + delta : retry?.Date;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Endpoint"] = endpoint switch
            {
                GogArchiveApiEndpoint.Library => "embed.gog.com/account/getFilteredProducts",
                GogArchiveApiEndpoint.Ownership => "embed.gog.com/user/data/games",
                GogArchiveApiEndpoint.Product => "api.gog.com/products/{id}",
                GogArchiveApiEndpoint.Downlink => "api.gog.com/products/{id}/downlink/…",
                _ => "GOG checksum endpoint"
            },
            ["HttpStatus"] = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
            ["SuccessfulResponsesBefore"] = successfulBefore.ToString(CultureInfo.InvariantCulture),
            ["SuccessfulProductResponsesBefore"] = successfulProductsBefore.ToString(CultureInfo.InvariantCulture),
            ["BearerSent"] = (request.Headers.Authorization is { Scheme: "Bearer", Parameter.Length: > 0 }).ToString(),
            ["Retry-After"] = retry?.Delta?.TotalSeconds.ToString(CultureInfo.InvariantCulture) ??
                retry?.Date?.ToString("R", CultureInfo.InvariantCulture) ?? (headers.Contains("Retry-After") ? "present" : "absent")
        };
        if (endpoint == GogArchiveApiEndpoint.Product && request.RequestUri?.AbsolutePath.Split('/') is ["", "products", var id] &&
            GogInstallService.IsArchiveProductId(id))
            fields["ProductId"] = id;
        foreach (var name in LimitHeaders)
            if (headers.TryGetValues(name, out var values))
                fields[name] = SafeLimitValue(values);
        return new(endpoint, response.StatusCode, retryAt, fields);
    }

    private static string SafeLimitValue(IEnumerable<string> values)
    {
        using var items = values.GetEnumerator();
        if (items.MoveNext() && long.TryParse(items.Current, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            !items.MoveNext())
            return number.ToString(CultureInfo.InvariantCulture);
        return "present";
    }
}
