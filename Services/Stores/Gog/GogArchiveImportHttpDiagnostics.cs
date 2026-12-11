using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveApiEndpoint { Library, Ownership, Product, Downlink, Checksum }
internal enum GogArchiveVerificationCancellationReason { Other, CancelButton, WindowClosing, ViewModelDisposed }

internal sealed class GogArchiveVerificationCancellation(CancellationToken token)
{
    private int _reason;

    internal GogArchiveVerificationCancellationReason Reason => (GogArchiveVerificationCancellationReason)Volatile.Read(ref _reason);

    internal void Record(GogArchiveVerificationCancellationReason reason)
    {
        if (!token.IsCancellationRequested)
            Interlocked.CompareExchange(ref _reason, (int)reason, (int)GogArchiveVerificationCancellationReason.Other);
    }
}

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

internal sealed class GogArchiveImportHttpDiagnostics(string phase = "Verification")
{
    private static readonly string[] LimitHeaders =
    [
        "RateLimit", "RateLimit-Policy", "RateLimit-Limit", "RateLimit-Remaining", "RateLimit-Reset",
        "X-Rate-Limit-Limit", "X-Rate-Limit-Remaining", "X-Rate-Limit-Reset",
        "X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset"
    ];

    private static readonly GogArchiveApiEndpoint[] Endpoints = Enum.GetValues<GogArchiveApiEndpoint>();
    private readonly int[] _successfulByEndpoint = new int[Endpoints.Length];
    private int _successful;
    private int _responses;
    internal int Responses => _responses;
    internal GogArchiveInventoryMetrics? VerificationMetrics { get; set; }
    internal (string Directory, string File)? LastInstaller { get; set; }
    private GogArchiveHttpObservation? _firstFailure;
    internal GogArchiveHttpObservation? FirstRestriction { get; private set; }

    internal void Observe(GogArchiveApiEndpoint endpoint, HttpRequestMessage request, HttpResponseMessage response)
    {
        _responses++;
        if (response.IsSuccessStatusCode)
        {
            _successful++;
            _successfulByEndpoint[(int)endpoint]++;
            return;
        }

        if (_firstFailure == null || FirstRestriction == null &&
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var observation = Describe(endpoint, request, response, _successful,
                _successfulByEndpoint[(int)GogArchiveApiEndpoint.Product]);
            var fields = new Dictionary<string, string>(observation.Fields, StringComparer.Ordinal);
            fields["Phase"] = phase;
            AddSuccessfulCounts(fields, "Before");
            observation = observation with { Fields = fields };
            _firstFailure ??= observation;
            if (observation.CatalogStatus != null)
                FirstRestriction ??= observation;
        }
    }

    internal void Report(IErrorService? errorService, GogArchiveImportPreview? preview, TimeSpan elapsed, bool cancelled,
        GogArchiveAdoptionResult? verification = null, GogArchiveVerificationCancellation? cancellation = null)
    {
        if (errorService == null)
            return;
        var correlation = Guid.NewGuid().ToString("N");
        const string failureMessage = "A GOG metadata request in the archive import preview did not succeed.";
        if (_firstFailure != null)
            Write("GogArchive.ImportHttpFailure", ErrorSeverity.Warning, failureMessage, _firstFailure.Fields);
        if (FirstRestriction != null && !ReferenceEquals(_firstFailure, FirstRestriction))
            Write("GogArchive.ImportHttpInterrupted", ErrorSeverity.Warning, failureMessage, FirstRestriction.Fields);

        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Outcome"] = cancelled ? "Cancelled" : verification?.CatalogStatus == GogArchiveCatalogStatus.AccountChanged
                ? "Interrupted" : preview != null || verification != null ? "Completed" : "Failed",
            ["Phase"] = phase,
            ["ElapsedMilliseconds"] = Count((long)elapsed.TotalMilliseconds),
            ["HttpResponses"] = Count(_responses),
            ["SuccessfulResponses"] = Count(_successful)
        };
        AddSuccessfulCounts(fields, "");
        if (preview != null)
        {
            fields["ReadStatus"] = preview.ReadStatus.ToString();
            fields["CatalogStatus"] = preview.CatalogStatus.ToString();
            fields["Products"] = Count(preview.Products.Count);
            fields["Directories"] = Count(preview.Metrics.Directories);
            fields["Files"] = Count(preview.Metrics.Files);
            fields["ResultDirectories"] = Count(preview.Rows.Select(row => row.Path).Distinct(FileSystemPathIdentity.Comparer).Count());
            fields["ResultRows"] = Count(preview.Rows.Count);
            fields["ProductRows"] = Count(preview.Rows.Count(row => row.Products.Count > 0));
            fields["MetadataRequestsStarted"] = Count(preview.Metrics.MetadataRequests);
            fields["InstallerOpens"] = Count(preview.Metrics.InstallerOpens);
            fields["HashPasses"] = Count(preview.Metrics.HashPasses);
            fields["InstallerBytesRead"] = Count(preview.Metrics.BytesRead);
            var counts = preview.Rows.ToLookup(row => row.Status);
            foreach (var status in Enum.GetValues<GogArchiveImportStatus>())
                fields["Rows" + status] = Count(counts[status].Count());
        }
        if (verification != null)
        {
            if (cancelled)
            {
                fields["CancellationReason"] = (cancellation?.Reason ?? GogArchiveVerificationCancellationReason.Other).ToString();
                if (LastInstaller is { } installer)
                {
                    fields["LastInstallerDirectory"] = installer.Directory;
                    fields["LastInstallerFile"] = installer.File;
                }
            }
            fields["CatalogStatus"] = verification.CatalogStatus?.ToString() ?? "Unavailable";
            foreach (var group in verification.Items.GroupBy(item => item.Status))
                fields["Sets" + group.Key] = Count(group.Count());
            if (verification.Metrics is { } metrics)
            {
                fields["InstallerOpens"] = Count(metrics.InstallerOpens);
                fields["HashPasses"] = Count(metrics.HashPasses);
                fields["InstallerBytesRead"] = Count(metrics.BytesRead);
            }
        }
        Write(verification == null ? "GogArchive.ImportPreviewRun" : "GogArchive.ImportVerificationRun",
            ErrorSeverity.Diagnostic, "GOG archive import run summary.", fields);

        void Write(string code, ErrorSeverity severity, string message, IReadOnlyDictionary<string, string> context)
        {
            try
            {
                errorService.Report(new ErrorReport(code, severity, nameof(GogArchiveInventory), message,
                    CorrelationId: correlation, Context: context));
            }
            catch (Exception)
            {
                // Optional diagnostic output must not discard the preview.
            }
        }
    }

    private void AddSuccessfulCounts(Dictionary<string, string> fields, string suffix)
    {
        foreach (var endpoint in Endpoints)
            fields[$"Successful{endpoint}Responses{suffix}"] = Count(_successfulByEndpoint[(int)endpoint]);
    }

    private static string Count(long count) => count.ToString(CultureInfo.InvariantCulture);

    internal static GogArchiveHttpObservation Describe(GogArchiveApiEndpoint endpoint, HttpRequestMessage request,
        HttpResponseMessage response, int successfulBefore, int successfulProductsBefore)
    {
        var headers = response.Headers;
        var retry = headers.RetryAfter;
        var now = DateTimeOffset.UtcNow;
        var retryAt = retry?.Delta is { } delta && delta <= DateTimeOffset.MaxValue - now ? now + delta : retry?.Date;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["EndpointType"] = endpoint.ToString(),
            ["Endpoint"] = endpoint switch
            {
                GogArchiveApiEndpoint.Library => "embed.gog.com/account/getFilteredProducts",
                GogArchiveApiEndpoint.Ownership => "embed.gog.com/user/data/games",
                GogArchiveApiEndpoint.Product => "api.gog.com/products/{id}",
                GogArchiveApiEndpoint.Downlink => "api.gog.com/products/{id}/downlink/…",
                _ => "GOG checksum endpoint"
            },
            ["HttpStatus"] = Count((int)response.StatusCode),
            ["SuccessfulResponsesBefore"] = Count(successfulBefore),
            ["SuccessfulProductResponsesBefore"] = Count(successfulProductsBefore),
            ["BearerSent"] = (request.Headers.Authorization is { Scheme: "Bearer", Parameter.Length: > 0 }).ToString(),
            ["Retry-After"] = retry?.Delta?.TotalSeconds.ToString(CultureInfo.InvariantCulture) ??
                retry?.Date?.ToString("R", CultureInfo.InvariantCulture) ?? (headers.Contains("Retry-After") ? "present" : "absent")
        };
        if (endpoint is GogArchiveApiEndpoint.Product or GogArchiveApiEndpoint.Downlink &&
            request.RequestUri?.AbsolutePath.Split('/') is ["", "products", var id, ..] &&
            GogInstallService.IsArchiveProductId(id))
            fields["ProductId"] = id;
        if (endpoint == GogArchiveApiEndpoint.Library && request.RequestUri is { } libraryUri)
            foreach (var parameter in libraryUri.Query.TrimStart('?').Split('&'))
                if (parameter.StartsWith("page=", StringComparison.Ordinal) &&
                    int.TryParse(parameter.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var page))
                    fields["LibraryPage"] = Count(page);
        foreach (var name in LimitHeaders)
            if (headers.TryGetValues(name, out var values))
                fields[name] = SafeLimitValue(values);
        return new(endpoint, response.StatusCode, retryAt, fields);
    }

    private static string SafeLimitValue(IEnumerable<string> values)
    {
        var entries = values.ToArray();
        if (entries is [var scalar] && long.TryParse(scalar, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return Count(number);
        // Structured rate limits may include partition keys. Keep only the standardized numeric parameters.
        var limits = new List<string>();
        foreach (var parameter in entries.SelectMany(entry => entry.Split(';', ',')))
        {
            var pair = parameter.Trim().Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair is ["r" or "t" or "q" or "w", var value] &&
                long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number))
                limits.Add(pair[0] + "=" + Count(number));
        }
        return limits.Count > 0 ? string.Join("; ", limits) : "present";
    }
}
