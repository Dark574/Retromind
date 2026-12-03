using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services;

internal static class MetadataFileStorage
{
    internal static bool Exists(string path) => LinuxFileSystemHelper.ReadEntryIdentity(path) != null;

    internal static FileStream OpenRead(string path) =>
        LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read,
            LinuxFileSystemHelper.ReadEntryIdentity(path));

    internal static bool HasPreviousData(string primary)
    {
        var name = Path.GetFileName(primary);
        return Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(primary)!, name + ".*")
            .Select(Path.GetFileName)
            .Any(entry => entry != null &&
                (entry.StartsWith(name + ".corrupt-", StringComparison.Ordinal) ||
                 entry.StartsWith(name + ".corrupt_", StringComparison.Ordinal) ||
                 entry.EndsWith(".rollback", StringComparison.Ordinal)));
    }

    internal static void TryQuarantine(string primary, string suffix)
    {
        try
        {
            if (LinuxFileSystemHelper.ReadEntryIdentity(primary) is { IsRegularFile: true })
            {
                File.Move(primary, primary + suffix + Guid.NewGuid().ToString("N"));
                LinuxFileSystemHelper.FlushDirectory(Path.GetDirectoryName(primary)!);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The primary or its quarantine still records that this store existed.
        }
    }

    internal static void PrepareTemporaryPath(string path)
    {
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) is { IsRegularFile: true })
            File.Delete(path);
    }

    internal static async Task WriteNewAsync(string path, string json)
    {
        using var stream = OpenNew(path);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteAsync(json).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    internal static void CopyNew(string source, string destination)
    {
        using var input = OpenRead(source);
        using var output = OpenNew(destination);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    internal static void Publish(string temporary, string target)
    {
        if (LinuxFileSystemHelper.ReadEntryIdentity(temporary) is not { IsRegularFile: true } ||
            LinuxFileSystemHelper.ReadEntryIdentity(target) is { IsRegularFile: false } ||
            !LinuxFileSystemHelper.TryRename(temporary, target))
            throw new IOException($"Could not publish the metadata file '{target}'.");
    }

    internal static void TryPublishCopy(string source, string target)
    {
        var temporary = CopyTemporaryPath(target);
        try
        {
            PrepareTemporaryPath(temporary);
            CopyNew(source, temporary);
            Publish(temporary, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The existing target survived a failed copy or rename.
        }
        finally
        {
            TryDeleteTemporaryFile(temporary);
        }
    }

    internal static string CopyTemporaryPath(string target) => target + ".copy.tmp";

    internal static void TryDeleteTemporaryFile(string path)
    {
        try { PrepareTemporaryPath(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static FileStream OpenNew(string path) =>
        LinuxFileSystemHelper.OpenRegularFile(path, FileMode.CreateNew, FileAccess.Write, null);
}
