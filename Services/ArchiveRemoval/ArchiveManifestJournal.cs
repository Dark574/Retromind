using System;
using System.IO;
using System.Text.Json;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;

namespace Retromind.Services.ArchiveRemoval;

// One journal per archive, under the provider's existing writer lease. The
// manifest's completion identifier is committed atomically with retirement.
internal sealed class ArchiveManifestJournal(DirectoryHandle directory, JsonSerializerOptions options)
{
    internal const string Name = ".retromind-removal.json";
    // Allow the local archive's complete 256-part selection, including JSON
    // escaping of the longest supported Unicode paths and their step stamps.
    private const int MaxBytes = 8 * 1024 * 1024;
    private ArchiveManifestRemoval? _document;
    private bool _committed;
    internal FileStamp? Stamp { get; private set; }
    internal ArchiveManifestRemoval? Pending => _committed ? null : _document;

    internal void Read(DirectoryHandle root, DownloadStore provider, Guid archive, FileStamp manifest, Guid? completed)
    {
        Stamp = directory.ObserveFile(Name);
        if (Stamp is not { } stamp) return;
        Require(stamp.Size is > 0 and <= MaxBytes);
        using var stream = directory.OpenRegularFile(Name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
        try { _document = JsonSerializer.Deserialize<ArchiveManifestRemoval>(stream, options); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid archive removal journal.", ex); }
        Require(directory.ObserveOpenedFile(stream) == stamp && _document?.IsValid(provider, archive.ToString("N")) == true);
        Verify();
        var snapshot = _document!.Selection.Snapshot!;
        var fileSystem = root.ReadExtFileSystemBinding();
        var binding = fileSystem == null ? ArchiveBinding.Exact : ArchiveBinding.Remounted;
        Require(snapshot.FileSystem == fileSystem && ArchiveFileEvidence.SameEntry(snapshot.Root, root.Identity, binding) &&
            (binding == ArchiveBinding.Remounted || snapshot.Mount == (root.ReadUniqueMountId() ?? root.Identity.MountId)));
        _committed = completed == _document.Progress.Operation;
        if (_committed)
        {
            Require(_document.Progress.Phase is RemovalPhase.Metadata or RemovalPhase.Returning &&
                root.ReadEntry(_document.Progress.Folder, out _) == null);
        }
        else Require(new ArchiveFileEvidence(snapshot.Manifest, true).Matches(manifest, binding));
    }

    internal void Verify() => Require(directory.ObserveFile(Name) == Stamp);

    internal void Save(ArchiveManifestRemoval document, Action verify)
    {
        Require(!_committed && (_document == null || _document.Progress.Operation == document.Progress.Operation));
        var temporary = ".retromind-removal-" + Guid.NewGuid().ToString("N") + ".tmp";
        EntryIdentity? identity = null;
        try
        {
            using (var stream = directory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
            {
                identity = created;
                JsonSerializer.Serialize(stream, document, options);
                Require(stream.Length <= MaxBytes);
                stream.Flush(flushToDisk: true);
            }
            verify();
            Verify();
            if (Stamp is { } previous) directory.Replace(temporary, identity.Value, Name, previous.Identity);
            else directory.PublishNew(temporary, identity.Value, Name);
            var published = identity.Value;
            identity = null;
            directory.Flush();
            Stamp = directory.ObserveFile(Name);
            Require(Stamp?.Identity == published);
            _document = document;
        }
        finally
        {
            if (identity is { } created) directory.RemoveTemporary(temporary, created);
        }
    }

    internal void ClearCompleted(Guid? completed, Action verify)
    {
        if (_document == null || _document.Progress.Operation != completed) return;
        // The manifest rename must be durable even when the previous process
        // exited immediately after that rename.
        Require(_document.Progress.Phase is RemovalPhase.Metadata or RemovalPhase.Returning);
        directory.Flush();
        verify();
        Verify();
        Require(directory.RemoveVerifiedFile(Name, Stamp!.Value) == VerifiedFileRemoval.Removed);
        directory.Flush();
        Stamp = null;
        _document = null;
        _committed = false;
    }
}
