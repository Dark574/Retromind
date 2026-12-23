using System;
using System.IO;
using System.Linq;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

// Persist the selected file across restarts without relying on Linux's process-local mount ID.
internal sealed record ItchLocalPackageSource(string Path, ulong Inode, long Length, long ChangeSeconds,
    uint ChangeNanoseconds, long WriteSeconds, uint WriteNanoseconds,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? DisplayVersion = null)
{
    internal bool IsValid => Path is { Length: > 0 and <= 4096 } && Path.Trim() == Path &&
        !Path.Any(char.IsControl) && !Path.Contains("://", StringComparison.Ordinal) &&
        Inode != 0 && Length is > 0 and <= ItchPackageTransfer.MaxPackageBytes &&
        ChangeNanoseconds < 1_000_000_000 && WriteNanoseconds < 1_000_000_000 &&
        ItchArchiveMetadata.ValidVersion(DisplayVersion);

    internal static ItchLocalPackageSource Capture(string dataRoot, string path, bool preferPortablePath)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || path.Trim() != path)
            throw new ItchException(ItchFailure.LocalSourceUnavailable);
        var fullPath = System.IO.Path.GetFullPath(path);
        using var file = OpenPath(dataRoot, fullPath);
        var stamp = file.Stamp;
        var source = new ItchLocalPackageSource(StoreInstallPathHelper.ToStoredPath(fullPath, preferPortablePath, dataRoot),
            stamp.Identity.Inode, stamp.Size, stamp.ChangeSeconds, stamp.ChangeNanoseconds, stamp.WriteSeconds, stamp.WriteNanoseconds);
        if (stamp.Size is <= 0 or > ItchPackageTransfer.MaxPackageBytes)
            throw new ItchException(ItchFailure.InvalidPackage);
        return source.IsValid ? source : throw new ItchException(ItchFailure.LocalSourceUnavailable);
    }

    internal ItchPackageFile Open(string dataRoot)
    {
        if (!IsValid || !StoreInstallPathHelper.TryResolveStoredPath(Path, out var fullPath, dataRoot))
            throw new ItchException(ItchFailure.LocalSourceUnavailable);
        var file = OpenPath(dataRoot, fullPath);
        var stamp = file.Stamp;
        if (stamp.Identity.Inode == Inode && stamp.Size == Length && stamp.ChangeSeconds == ChangeSeconds &&
            stamp.ChangeNanoseconds == ChangeNanoseconds && stamp.WriteSeconds == WriteSeconds && stamp.WriteNanoseconds == WriteNanoseconds)
            return file;
        file.Dispose();
        throw new ItchException(ItchFailure.LocalSourceChanged);
    }

    private static ItchPackageFile OpenPath(string dataRoot, string fullPath)
    {
        // A user-supplied source cannot also be a temporary file owned by the install queue.
        if (StoreMutationSafety.Contains(System.IO.Path.Combine(dataRoot, "State", "Downloads", "Itch"), fullPath) ||
            fullPath.Split('/').Any(part => part.StartsWith(".download-", StringComparison.Ordinal) || part.StartsWith(".extract-", StringComparison.Ordinal)))
            throw new ItchException(ItchFailure.LocalSourceUnavailable);
        try
        {
            var parent = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
            return ItchPackageFile.Open(parent, System.IO.Path.GetFileName(fullPath), manual: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ItchException(ItchFailure.LocalSourceUnavailable);
        }
    }
}
