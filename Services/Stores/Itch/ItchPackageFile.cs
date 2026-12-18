using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

// Hash and extract through the same read-only descriptor, regardless of package provenance.
internal sealed class ItchPackageFile : IDisposable
{
    private readonly StoreDirectoryDeletionHelper.DirectoryIdentity _parent;
    private readonly LinuxFileSystemHelper.DirectoryHandle _directory;
    private readonly string _name;
    private readonly bool _manual;
    private readonly Action? _verifyArchive;
    private readonly IDisposable? _archiveLease;
    internal LinuxFileSystemHelper.FileStamp Stamp { get; }
    internal FileStream Stream { get; }
    internal string FilePath => Path.Combine(_parent.Path, _name);

    private ItchPackageFile(StoreDirectoryDeletionHelper.DirectoryIdentity parent, string name, bool manual,
        LinuxFileSystemHelper.DirectoryHandle directory, LinuxFileSystemHelper.FileStamp stamp, FileStream stream,
        Action? verifyArchive, IDisposable? archiveLease)
    {
        _parent = parent;
        _directory = directory;
        _name = name;
        _manual = manual;
        _verifyArchive = verifyArchive;
        _archiveLease = archiveLease;
        Stamp = stamp;
        Stream = stream;
    }

    internal static ItchPackageFile Open(StoreDirectoryDeletionHelper.DirectoryIdentity parent, string name, bool manual = false,
        Action? verifyArchive = null, IDisposable? archiveLease = null)
    {
        var directory = new LinuxFileSystemHelper.DirectoryHandle(parent.Path, parent.Entry);
        FileStream? stream = null;
        try
        {
            var stamp = directory.ObserveFile(name) ?? throw new ItchException(manual
                ? ItchFailure.LocalSourceUnavailable : ItchFailure.InvalidPackage);
            stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
            var file = new ItchPackageFile(parent, name, manual, directory, stamp, stream, verifyArchive, archiveLease);
            file.Verify();
            return file;
        }
        catch
        {
            stream?.Dispose();
            directory.Dispose();
            throw;
        }
    }

    internal async Task<ItchLocalPackage> HashAsync(ItchLocalPackage? expected, Action<DownloadProgress>? progress, CancellationToken ct)
    {
        if (Stamp.Size is <= 0 or > ItchPackageTransfer.MaxPackageBytes ||
            expected != null && (expected.Length != Stamp.Size || !ItchPackageTransfer.IsValidHash(expected.Sha256)))
            throw new ItchException(ItchFailure.InvalidPackage);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long length = 0;
        try
        {
            while (length < Stamp.Size)
            {
                var size = (int)Math.Min(buffer.Length, Stamp.Size - length);
                var count = await Stream.ReadAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
                if (count == 0)
                    throw new ItchException(ItchFailure.InvalidPackage);
                length += count;
                sha.AppendData(buffer, 0, count);
                progress?.Invoke(new DownloadProgress(length, Stamp.Size));
            }
        }
        catch (Exception exception) when (exception is IOException or ItchException)
        {
            Verify();
            throw;
        }
        Verify();
        Stream.Position = 0;
        var hash = Convert.ToHexString(sha.GetHashAndReset());
        if (expected != null && !string.Equals(expected.Sha256, hash, StringComparison.Ordinal))
            throw new ItchException(ItchFailure.InvalidPackage);
        return expected ?? new ItchLocalPackage(length, hash);
    }

    internal void Verify()
    {
        _verifyArchive?.Invoke();
        try
        {
            _parent.Verify();
            if (_directory.ObserveOpenedFile(Stream) == Stamp && _directory.ObserveFile(_name) == Stamp)
                return;
        }
        catch (Exception exception) when (_manual && exception is IOException or UnauthorizedAccessException) { }
        throw new ItchException(_manual ? ItchFailure.LocalSourceChanged : ItchFailure.InvalidPackage);
    }

    internal bool MoveStagedTo(LinuxFileSystemHelper.DirectoryHandle destination, string name)
    {
        if (_manual || Stamp.Identity.MountId != destination.Identity.MountId)
            return false;
        Verify();
        _directory.MoveEntryTo(_name, destination, name);
        destination.Flush();
        _directory.Flush();
        if (destination.ObserveFile(name) is not { } moved ||
            (moved with { ChangeSeconds = Stamp.ChangeSeconds, ChangeNanoseconds = Stamp.ChangeNanoseconds }) != Stamp)
            throw new ItchException(ItchFailure.InvalidPackage);
        return true;
    }

    public void Dispose()
    {
        Stream.Dispose();
        _directory.Dispose();
        _archiveLease?.Dispose();
    }
}
