using System.IO;
using System.Threading;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal (GogArchiveOverview Overview, GogArchiveLocalObservation? Ignored) ReadFileSearchOverview(
        DownloadSettings selection, CancellationToken ct)
    {
        using var archive = Open(selection);
        if (!WriterIdle(archive)) throw new IOException("The GOG archive is busy.");
        var overview = ReadOverview(archive, ct, checkMissingReceipts: false);
        var prior = overview.Manifest.IgnoredImports.IsEmpty ? null : checks?.ReadLocalObservation(GogArchiveTarget.Capture(selection));
        return (overview, overview.CheckBinding?.Continues(prior?.Binding) == true ? prior : null);
    }

    internal bool FileSearchOverviewIsCurrent(DownloadSettings selection, GogArchiveOverview overview, CancellationToken ct)
    {
        using var archive = Open(selection);
        return WriterIdle(archive) && MatchesOverview(archive, overview, ct);
    }
}
