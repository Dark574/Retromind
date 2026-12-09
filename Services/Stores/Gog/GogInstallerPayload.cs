using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

// A local receipt describes bytes Retromind prepared. Only provider hashes identify current provider content.
internal sealed record GogInstallerPayload(int Version, string PackageRevision, GogInstallerPayload.FileDigest[] Files)
{
    internal sealed record FileDigest(string Name, long Size, string Sha256);

    internal string Revision => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));

    internal static async Task<GogInstallerPayload> CaptureAsync(GogInstallerPackage package, string directory,
        CancellationToken ct)
    {
        var names = GogInstallerArchive.GetSafeFileNames(package);
        var digests = new FileDigest[names.Length];
        for (var index = 0; index < names.Length; index++)
        {
            var path = Path.Combine(directory, names[index]);
            using var stream = GogInstallerArchive.OpenRead(path);
            digests[index] = new(names[index], stream.Length,
                Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)));
        }
        return new GogInstallerPayload(1, GogInstallerArchive.GetRevision(package), digests);
    }

    internal static async Task<GogInstallerPayload?> VerifyAsync(GogInstallerPackage package, string directory,
        string revision, CancellationToken ct)
    {
        var path = ReceiptPath(directory, GogInstallerArchive.GetRevision(package));
        if (GogInstallerArchive.EnsureSafeFile(path) is not { } entry)
            return null;
        using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        var receipt = await ReadAsync(stream, ct).ConfigureAwait(false);
        if (receipt is not { Version: 1, Files: not null } ||
            receipt.PackageRevision != GogInstallerArchive.GetRevision(package) || receipt.Revision != revision ||
            !GogInstallerArchive.GetSafeFileNames(package).SequenceEqual(receipt.Files.Select(file => file?.Name)))
            return null;

        foreach (var file in receipt.Files)
            if (!await MatchesFileAsync(Path.Combine(directory, file.Name), file, ct).ConfigureAwait(false))
                return null;
        return receipt;
    }

    internal static async Task<GogInstallerPayload?> ReadAsync(Stream stream, CancellationToken ct)
    {
        if (stream.Length is > 262144 or 0)
            return null;
        try { return await JsonSerializer.DeserializeAsync<GogInstallerPayload>(stream, cancellationToken: ct).ConfigureAwait(false); }
        catch (JsonException) { return null; }
    }

    internal static async Task<bool> MatchesFileAsync(string path, FileDigest file, CancellationToken ct)
    {
        if (GogInstallerArchive.EnsureSafeFile(path) is not { } current)
            return false;
        using var input = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, current);
        return input.Length > 0 && input.Length == file.Size &&
            Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false)) == file.Sha256;
    }

    internal void Write(string directory) =>
        GogInstallerArchive.WriteMetadata(ReceiptPath(directory, PackageRevision), this);

    internal static bool HasArchiveRetry(string directory) =>
        GogInstallerArchive.EnsureSafeFile(ArchiveRetryPath(directory)) != null;

    internal static string? ReadArchiveRetryRevision(string directory)
    {
        var path = ArchiveRetryPath(directory);
        if (GogInstallerArchive.EnsureSafeFile(path) is not { } entry)
            return null;
        using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        if (stream.Length is > 128 or 0)
            return null;
        try
        {
            var revision = JsonSerializer.Deserialize<string>(stream);
            return revision is { Length: 64 } && revision.All(Uri.IsHexDigit) ? revision : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static void RememberArchiveRetry(string directory, string payloadRevision) =>
        GogInstallerArchive.WriteMetadata(ArchiveRetryPath(directory), payloadRevision);

    internal static void ClearArchiveRetry(string directory, string payloadRevision)
    {
        if (ReadArchiveRetryRevision(directory) == payloadRevision)
            GogInstallerArchive.DeleteRegularFile(ArchiveRetryPath(directory));
    }

    private static string ArchiveRetryPath(string directory) =>
        Path.Combine(directory, ".retromind-gog-archive-pending-v1");

    internal static string ReceiptPath(string directory, string packageRevision) =>
        Path.Combine(directory, ".retromind-gog-payload-v1-" + packageRevision + ".json");
}
