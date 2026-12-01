using System;
using Retromind.Resources;

namespace Retromind.Services.Scrapers;

internal enum ScreenScraperFailure
{
    Configuration,
    Authentication,
    Restricted,
    Unavailable,
    ClientBlocked,
    Network,
    Timeout,
    Response,
    Http
}

internal sealed class ScreenScraperException(ScreenScraperFailure failure, string message)
    : InvalidOperationException(message)
{
    internal ScreenScraperFailure Failure { get; } = failure;

    internal static string MessageFor(string key, string fallback) =>
        Strings.ResourceManager.GetString("Metadata.ScreenScraper." + key, Strings.Culture) ?? fallback;
}
