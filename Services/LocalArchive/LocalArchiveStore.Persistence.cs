using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.LocalArchive.LocalArchiveManifest;

namespace Retromind.Services.LocalArchive;

internal sealed partial class LocalArchiveStore
{
    internal const string ManifestName = "manifest.json";
    internal const string MarkerName = "volume";
    internal const string ProfileBindingName = ".retromind-local-archive-binding-v1";
    private const string CommonFolder = DownloadSettings.DefaultGameArchiveRoot;
    private const string LocalFolder = DownloadSettings.LocalArchiveFolder;
    private readonly string _profile;
    private readonly bool _defaultLocation;
    private readonly Action? _beforeManifestPublish;
    private readonly Action<LocalTransferCheckpoint>? _transferCheckpoint;
    private readonly string[] _protectedRoots;
    private readonly DownloadSettings? _sharedSettings;
    private readonly bool _confirmingShared;
    private readonly DownloadSettings? _transferSettings;
    private readonly DownloadManagerService? _transferQueue;
    private readonly Stores.Gog.GogArchiveManifestStore? _transferGog;

    internal LocalArchiveStore(string dataRoot, string? archiveRoot = null, Action? beforeManifestPublish = null,
        string[]? protectedRoots = null, DownloadSettings? sharedSettings = null, bool confirmingShared = false, DownloadManagerService? transferQueue = null,
        Stores.Gog.GogArchiveManifestStore? transferGog = null,
        Action<LocalTransferCheckpoint>? transferCheckpoint = null)
    {
        _profile = Path.GetFullPath(dataRoot);
        _transferSettings = sharedSettings;
        _transferQueue = transferQueue;
        _transferGog = transferGog;
        _transferCheckpoint = transferCheckpoint;
        _sharedSettings = sharedSettings?.GameArchiveRoot != null ? sharedSettings : null;
        _confirmingShared = confirmingShared;
        _defaultLocation = archiveRoot == null && _sharedSettings == null;
        if (_sharedSettings != null)
            archiveRoot = GameArchiveConfiguration.Resolve(_sharedSettings.EffectiveLocalArchiveDirectory, _profile);
        ArchiveFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveRoot ?? Path.Combine(_profile, CommonFolder, LocalFolder)));
        _beforeManifestPublish = beforeManifestPublish;
        _protectedRoots = protectedRoots ?? [];
    }

    internal string ArchiveFolder { get; }

    internal static Guid ConfirmSharedArchive(string dataRoot, DownloadSettings settings)
    {
        var store = new LocalArchiveStore(dataRoot, sharedSettings: settings, confirmingShared: true);
        using var volume = store.OpenVolume(allowMissing: false)!;
        using var metadata = OpenMetadata(volume, write: true, allowRemoval: true)!;
        return metadata.Manifest.Archive;
    }

    internal void ValidateConnection()
    {
        using var volume = OpenVolume(allowMissing: false)!;
        VerifyMarker(volume);
    }

    internal Task<LocalArchiveManifest?> BrowseAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var volume = OpenVolume(allowMissing: true);
        using var metadata = volume == null ? null : OpenMetadata(volume, write: false, allowRemoval: true);
        return metadata?.Manifest;
    }, ct);

    internal Task<string> PrepareFolderAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        using var existing = OpenVolume(allowMissing: true);
        if (existing != null)
        {
            VerifyMarker(existing);
            return ArchiveFolder;
        }
        // Only the fixed portable location can be created by this import dialog.
        if (!_defaultLocation)
            throw new LocalArchiveException(LocalArchiveFailure.Unavailable);
        var profile = StoreDirectoryDeletionHelper.CaptureDirectory(_profile);
        using var profileDirectory = new DirectoryHandle(profile.Path, profile.Entry);
        try
        {
            var commonPath = Path.Combine(_profile, CommonFolder);
            if (profileDirectory.ReadEntry(CommonFolder, out _) == null)
            {
                using var created = profileDirectory.CreateChildDirectory(CommonFolder);
            }
            var parent = StoreDirectoryDeletionHelper.CaptureDirectory(commonPath);
            using var common = new DirectoryHandle(parent.Path, parent.Entry);
            if (ReadBinding(profileDirectory) != null)
                throw new LocalArchiveException(LocalArchiveFailure.Unavailable);
            if (common.ReadEntry(LocalFolder, out _) == null)
            {
                using var created = common.CreateChildDirectory(LocalFolder);
            }
            using var initialized = OpenVolume(allowMissing: false);
            return ArchiveFolder;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            throw new LocalArchiveException(LocalArchiveFailure.CannotSave, inner: ex);
        }
    }, ct);

    private Volume? OpenVolume(bool allowMissing)
    {
        if (_sharedSettings != null)
        {
            try { GameArchiveConfiguration.Validate(_sharedSettings, _profile, LocalFolder); }
            catch (GameArchiveConfigurationException ex)
            { throw new LocalArchiveException(ex.Connection == GameArchiveConnection.Missing ? LocalArchiveFailure.Unavailable : LocalArchiveFailure.DifferentArchive, inner: ex); }
            if (!_confirmingShared && _sharedSettings.LocalArchiveIdentity == null)
                throw new LocalArchiveException(LocalArchiveFailure.Unavailable);
        }
        foreach (var existing in _protectedRoots)
        {
            if (StoreMutationSafety.Contains(existing, ArchiveFolder) || StoreMutationSafety.Contains(ArchiveFolder, existing))
                throw new LocalArchiveException(LocalArchiveFailure.ProviderOverlap);
        }
        var profile = StoreDirectoryDeletionHelper.CaptureDirectory(_profile);
        var profileDirectory = new DirectoryHandle(profile.Path, profile.Entry);
        try
        {
            var expected = _sharedSettings == null ? ReadBinding(profileDirectory) :
                _sharedSettings.LocalArchiveIdentity is { } id ? new ArchiveBinding(id, null) : null;
            if (ReadEntryIdentity(ArchiveFolder) == null)
            {
                if (allowMissing && expected == null && !StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(ArchiveFolder))
                {
                    profileDirectory.Dispose();
                    return null;
                }
                throw new LocalArchiveException(LocalArchiveFailure.Unavailable);
            }

            var root = StoreDirectoryDeletionHelper.CaptureDirectory(ArchiveFolder);
            var handle = new DirectoryHandle(root.Path, root.Entry);
            try
            {
                if (expected?.Position is { } position && handle.ReadExtFileSystemBinding() != position)
                    throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
                return new Volume(profile, profileDirectory, root, handle, expected, _sharedSettings != null);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            profileDirectory.Dispose();
            throw new LocalArchiveException(LocalArchiveFailure.Unavailable, inner: ex);
        }
        catch
        {
            profileDirectory.Dispose();
            throw;
        }
    }

    private static Metadata? OpenMetadata(Volume volume, bool write, bool allowRemoval = false,
        bool exclusive = false, LocalArchiveCatalog? observed = null, bool allowTransfer = false)
    {
        DirectoryHandle? directory = null;
        FileStream? lease = null;
        try
        {
            volume.Verify();
            var identity = volume.Root.ReadEntry(MetadataDirectory, out _);
            if (identity == null)
            {
                if (volume.Expected != null)
                    throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
                if (!write)
                    return null;
                InitializeArchive(volume);
                identity = volume.Root.ReadEntry(MetadataDirectory, out _);
            }

            directory = volume.Root.OpenChildDirectory(MetadataDirectory, identity ??
                throw new LocalArchiveException(LocalArchiveFailure.Unavailable));
            var marker = directory.ObserveFile(MarkerName) ?? throw new LocalArchiveException(LocalArchiveFailure.Damaged);
            lease = directory.OpenRegularFile(MarkerName, FileMode.Open, FileAccess.Read, marker.Identity, out _);
            if (!(write || exclusive ? DirectoryHandle.TryTakeExclusiveLease(lease) : DirectoryHandle.TryTakeSharedLease(lease)))
                throw new LocalArchiveException(LocalArchiveFailure.Busy);
            if ((write || exclusive) && !allowTransfer && directory.ReadEntry(TransferJournalName, out _) != null)
                throw new LocalArchiveException(LocalArchiveFailure.Busy);
            var archive = ReadIdentity(lease, marker);
            if (volume.Expected is { } expected && archive != expected)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);

            var manifestStamp = directory.ObserveFile(ManifestName) ?? throw new LocalArchiveException(LocalArchiveFailure.Damaged);
            if (observed?.Stamp is { } expectedStamp && expectedStamp != manifestStamp)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
            var manifest = observed?.Stamp == manifestStamp ? observed.Manifest with { Removal = null } : ReadManifest(directory, manifestStamp);
            if (manifest.Archive != archive)
                throw new LocalArchiveException(LocalArchiveFailure.Damaged);
            var journal = new ArchiveManifestJournal(directory, Json);
            try { journal.Read(volume.Root, DownloadStore.Local, archive, manifestStamp, manifest.CompletedRemoval); }
            catch (InvalidDataException ex) { throw new LocalArchiveException(LocalArchiveFailure.Damaged, inner: ex); }
            if (journal.Stamp != null && manifest.Version == LegacyVersion ||
                observed != null && observed.JournalStamp != journal.Stamp)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
            if (journal.Pending != null && !allowRemoval)
                throw new LocalArchiveException(LocalArchiveFailure.Busy);
            var index = observed?.Stamp == manifestStamp ? observed.Index : manifest.Index();

            volume.Verify();
            if (volume.Root.ReadEntry(MetadataDirectory, out _) != directory.Identity ||
                directory.ObserveFile(MarkerName) != marker || directory.ObserveFile(ManifestName) != manifestStamp)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);

            if (write)
                volume.Bind(archive);
            var result = new Metadata(volume, directory, lease, marker, manifestStamp, manifest, index, journal);
            if (write && !allowRemoval) result.ClearCompletedRemoval();
            directory = null;
            lease = null;
            return result;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            throw new LocalArchiveException(LocalArchiveFailure.Damaged, inner: ex);
        }
        finally
        {
            lease?.Dispose();
            directory?.Dispose();
        }
    }

    private static void InitializeArchive(Volume volume)
    {
        var name = ".retromind-local-init-" + Guid.NewGuid().ToString("N");
        try
        {
            using var staged = volume.Root.CreateChildDirectory(name);
            var published = false;
            EntryIdentity? marker = null;
            EntryIdentity? manifest = null;
            try
            {
                var id = Guid.NewGuid();
                WriteNew(staged, MarkerName, stream => WriteIdentity(stream, id), out marker);
                WriteNew(staged, ManifestName, stream => JsonSerializer.Serialize(stream,
                    new LocalArchiveManifest(CurrentVersion, id, [], []), Json), out manifest);
                staged.Flush();
                volume.Verify();
                try { volume.Root.PublishNewDirectory(name, staged.Identity, MetadataDirectory); }
                catch (IOException ex) when (ex.HResult is 22 or 38 or 95)
                { throw new LocalArchiveException(LocalArchiveFailure.UnsupportedFileSystem, inner: ex); }
                published = true;
                volume.Root.Flush();
            }
            finally
            {
                if (!published)
                {
                    RemoveTemporary(staged, MarkerName, marker);
                    RemoveTemporary(staged, ManifestName, manifest);
                    try { volume.Root.RemoveEmptyChildDirectory(name, staged.Identity); }
                    catch (Exception ex) when (IsFileError(ex)) { }
                }
            }
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            throw new LocalArchiveException(LocalArchiveFailure.CannotSave, inner: ex);
        }
    }

    private static void RemoveTemporary(DirectoryHandle directory, string name, EntryIdentity? identity)
    {
        if (identity is not { } created)
            return;
        try { directory.RemoveTemporary(name, created); }
        catch (Exception ex) when (IsFileError(ex)) { }
    }

    private static void WriteNew(DirectoryHandle directory, string name, Action<FileStream> write, out EntryIdentity? identity)
    {
        identity = null;
        using var stream = directory.OpenRegularFile(name, FileMode.CreateNew, FileAccess.Write, null, out var created);
        identity = created;
        write(stream);
        stream.Flush(flushToDisk: true);
    }

    private static LocalArchiveManifest ReadManifest(DirectoryHandle directory, FileStamp stamp)
    {
        if (stamp.Size > MaxBytes)
            throw new LocalArchiveException(LocalArchiveFailure.ArchiveTooLarge);
        using var stream = directory.OpenRegularFile(ManifestName, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
        var payload = new byte[checked((int)stamp.Size)];
        stream.ReadExactly(payload);
        if (directory.ObserveOpenedFile(stream) != stamp || directory.ObserveFile(ManifestName) != stamp)
            throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        try
        {
            var reader = new Utf8JsonReader(payload, new JsonReaderOptions { MaxDepth = Json.MaxDepth });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var version = reader.ValueTextEquals("version"u8);
                reader.Read();
                if (version)
                {
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var schema))
                        throw new JsonException();
                    if (!SupportsVersion(schema))
                        throw new LocalArchiveException(LocalArchiveFailure.FormatVersion);
                    var manifest = JsonSerializer.Deserialize<LocalArchiveManifest>(payload, Json) ?? throw new JsonException();
                    if (manifest.Removal != null) throw new JsonException();
                    return manifest;
                }
                reader.Skip();
            }
            throw new JsonException();
        }
        catch (JsonException ex)
        {
            throw new LocalArchiveException(LocalArchiveFailure.Damaged, inner: ex);
        }
    }

    private static Guid? ReadIdentity(DirectoryHandle directory, string name) =>
        ReadToken(directory, name, 32) is { } token ? ParseIdentity(token) : null;

    private sealed record ArchiveBinding(Guid Id, string? Position);

    private static ArchiveBinding? ReadBinding(DirectoryHandle directory)
    {
        var token = ReadToken(directory, ProfileBindingName, 66);
        if (token == null)
            return null;
        var pieces = token.Split('\n');
        if (pieces is [var id])
            return new(ParseIdentity(id), null);
        if (pieces is [var bound, var position] && position.Length == 33 && position[16] == ':' &&
            IsHex(position.AsSpan(0, 16)) && IsHex(position.AsSpan(17)))
            return new(ParseIdentity(bound), position);
        throw new LocalArchiveException(LocalArchiveFailure.Damaged);

        static bool IsHex(ReadOnlySpan<char> value) => value.IndexOfAnyExcept("0123456789ABCDEF") < 0;
    }

    private static string? ReadToken(DirectoryHandle directory, string name, int maximum)
    {
        try
        {
            if (directory.ObserveFile(name) is not { } stamp)
                return null;
            using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
            var token = ReadToken(stream, stamp, maximum);
            if (directory.ObserveFile(name) != stamp || directory.ObserveOpenedFile(stream) != stamp)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
            return token;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            throw new LocalArchiveException(LocalArchiveFailure.Damaged, inner: ex);
        }
    }

    private static Guid ReadIdentity(FileStream stream, FileStamp stamp) => ParseIdentity(ReadToken(stream, stamp, 32));

    private static string ReadToken(FileStream stream, FileStamp stamp, int maximum)
    {
        if (stamp.Size is < 32 || stamp.Size > maximum)
            throw new LocalArchiveException(LocalArchiveFailure.Damaged);
        Span<byte> token = stackalloc byte[(int)stamp.Size];
        stream.ReadExactly(token);
        return Encoding.ASCII.GetString(token);
    }

    private static Guid ParseIdentity(string token) => token.Length == 32 && Guid.TryParseExact(token, "N", out var value) && value != Guid.Empty
        ? value : throw new LocalArchiveException(LocalArchiveFailure.Damaged);

    private static void WriteIdentity(FileStream stream, Guid id) => stream.Write(Encoding.ASCII.GetBytes(id.ToString("N")));

    private static bool IsFileError(Exception ex) =>
        ex is not LocalArchiveException && ex is IOException or UnauthorizedAccessException or ArgumentException;

    private sealed class Volume(StoreDirectoryDeletionHelper.DirectoryIdentity profile, DirectoryHandle profileDirectory,
        StoreDirectoryDeletionHelper.DirectoryIdentity anchor, DirectoryHandle root, ArchiveBinding? expected, bool shared) : IDisposable
    {
        private readonly ulong? _mount = root.ReadUniqueMountId();
        internal DirectoryHandle Root => root;
        internal string Path => anchor.Path;
        private ArchiveBinding? Binding { get; set; } = expected;
        internal Guid? Expected => Binding?.Id;

        internal void Verify()
        {
            try
            {
                profile.Verify();
                anchor.Verify();
                if (_mount != null && ReadUniqueMountId(anchor.Path) != _mount ||
                    !shared && ReadBinding(profileDirectory) != Binding)
                    throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                throw new LocalArchiveException(LocalArchiveFailure.Unavailable, inner: ex);
            }
        }

        internal void Bind(Guid id)
        {
            if (Expected == id)
                return;
            if (shared)
            {
                Binding = new(id, null);
                return;
            }
            var temporary = ".retromind-local-bind-" + Guid.NewGuid().ToString("N");
            EntryIdentity? identity = null;
            var position = root.ReadExtFileSystemBinding();
            try
            {
                Verify();
                using (var stream = profileDirectory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
                {
                    identity = created;
                    WriteIdentity(stream, id);
                    if (position != null)
                        stream.Write(Encoding.ASCII.GetBytes("\n" + position));
                    stream.Flush(flushToDisk: true);
                }
                Verify();
                profileDirectory.PublishNew(temporary, identity.Value, ProfileBindingName);
                identity = null;
                profileDirectory.Flush();
                Binding = new(id, position);
                Verify();
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                throw new LocalArchiveException(LocalArchiveFailure.CannotSave, inner: ex);
            }
            finally
            {
                RemoveTemporary(profileDirectory, temporary, identity);
            }
        }

        public void Dispose()
        {
            root.Dispose();
            profileDirectory.Dispose();
        }
    }

    private sealed class Metadata(Volume volume, DirectoryHandle directory, FileStream lease, FileStamp marker,
        FileStamp manifestStamp, LocalArchiveManifest manifest, LocalArchiveIndex index, ArchiveManifestJournal journal) : IDisposable
    {
        internal LocalArchiveManifest Manifest => journal.Pending is { } pending ? manifest with { Removal = pending } : manifest;
        internal LocalArchiveIndex Index => index;
        internal DirectoryHandle Directory => directory;
        internal LocalArchiveCatalog Catalog => new(Manifest, index, manifestStamp, journal.Stamp);
        internal FileStamp Stamp => manifestStamp;
        internal FileStamp? JournalStamp => journal.Stamp;

        internal void Verify()
        {
            volume.Verify();
            if (volume.Root.ReadEntry(MetadataDirectory, out _) != directory.Identity ||
                directory.ObserveFile(MarkerName) != marker || directory.ObserveFile(ManifestName) != manifestStamp)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
            journal.Verify();
        }

        internal void SaveRemoval(ArchiveManifestRemoval progress, Action verify) => journal.Save(progress, verify);

        internal void ClearCompletedRemoval() => journal.ClearCompleted(manifest.CompletedRemoval, Verify);

        internal void Save(LocalArchiveManifest updated, Action beforePublish, LocalArchiveIndex? updatedIndex = null)
        {
            updated = updated with { Version = CurrentVersion, Removal = null };
            var temporary = "manifest-" + Guid.NewGuid().ToString("N") + ".tmp";
            EntryIdentity? identity = null;
            try
            {
                using (var file = directory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
                {
                    identity = created;
                    JsonSerializer.Serialize(file, updated, Json);
                    if (file.Length > MaxBytes)
                        throw new LocalArchiveException(LocalArchiveFailure.ArchiveTooLarge);
                    file.Flush(flushToDisk: true);
                }
                beforePublish();
                Verify();
                var published = identity.Value;
                directory.Replace(temporary, published, ManifestName, manifestStamp.Identity);
                identity = null;
                directory.Flush();
                volume.Verify();
                manifestStamp = directory.ObserveFile(ManifestName) ?? throw new IOException("The archive manifest disappeared.");
                if (manifestStamp.Identity != published)
                    throw new IOException("The published archive manifest changed.");
                manifest = updated;
                if (updatedIndex != null) index = updatedIndex;
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                throw new LocalArchiveException(LocalArchiveFailure.CannotSave, inner: ex);
            }
            finally
            {
                RemoveTemporary(directory, temporary, identity);
            }
        }

        public void Dispose()
        {
            lease.Dispose();
            directory.Dispose();
        }
    }
}
