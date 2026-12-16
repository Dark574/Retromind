using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal static class GogInterruptedStaging
{
    internal static string PathForAttempt(string original, Guid? job, int attempt) =>
        job is { } id && attempt > 0 ? Prefix(original, id) + attempt.ToString(CultureInfo.InvariantCulture) : original;

    internal static int LatestAttempt(string original, Guid job, int saved)
    {
        var parent = Path.GetDirectoryName(original)!;
        GogInstallerArchive.EnsureSafeDirectory(parent);
        if (!Directory.Exists(parent))
            return saved;
        var prefix = Path.GetFileName(Prefix(original, job));
        foreach (var entry in Directory.EnumerateFileSystemEntries(parent, prefix + "*"))
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                name == prefix + number.ToString(CultureInfo.InvariantCulture))
                saved = Math.Max(saved, number);
        }
        return saved;
    }

    internal static bool RequiresFreshAttempt(GogInstallerPackage package, string path, Guid? job = null)
    {
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) == null)
            return false;
        var staging = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(staging.Path, staging.Entry);
        var names = GogInstallerArchive.GetSafeFileNames(package);
        // A complete protected installer has its own recovery flow. The alternate path is only for partial transfers.
        if (names.All(name => directory.ReadEntry(name, out _) != null))
            return false;
        var partialNames = names.SelectMany(name => new[] { name + ".part", name + ".part.identity" }).ToArray();
        if (!partialNames.Any(name => directory.ReadEntry(name, out _) != null))
            return false;
        try
        {
            var recorded = GogStagingEvidence.Read(directory)?.Evidence;
            return recorded == null || recorded.QueueJobId != job || !recorded.MatchesPackage(package) ||
                !recorded.MatchesParts(directory) || partialNames.Any(name => directory.ObserveFile(name) !=
                    (recorded.Transfers?.TryGetValue(name, out var expected) == true ? expected : null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Inconclusive evidence leaves the old directory untouched.
            return true;
        }
    }

    internal static int CreateNextAttempt(string original, Guid job, int current)
    {
        var next = checked(current + 1);
        var identity = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(original)!);
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(identity.Path, identity.Entry);
        identity.Verify();
        using var created = parent.CreateChildDirectory(Path.GetFileName(PathForAttempt(original, job, next)));
        parent.Flush();
        return next;
    }

    private static string Prefix(string original, Guid job) => original + ".retry-" + job.ToString("N") + "-";
}
