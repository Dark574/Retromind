using System;
using System.IO;
using System.Text;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.ArchiveRemoval;

// The local archive owns the transfer journal. This small source-volume marker
// prevents concurrent provider writers, including after a process interruption.
// All callers hold the provider's existing writer lease when changing it.
internal static class ArchiveTransferGuard
{
    internal const string Name = ".retromind-local-transfer";

    internal static bool Allows(DirectoryHandle root, Guid? operation = null)
    {
        if (root.ReadEntry(Name, out _) == null) return true;
        return operation != null && Read(root, out _) == operation;
    }

    internal static void Mark(DirectoryHandle root, Guid operation, Action verify)
    {
        if (Read(root, out _) is { } known)
        {
            if (known != operation) throw new IOException("Another archive transfer is pending.");
            return;
        }
        var temporary = Name + "-" + operation.ToString("N") + ".tmp";
        if (root.ObserveFile(temporary) is { } abandoned)
        {
            verify();
            if (root.RemoveVerifiedFile(temporary, abandoned) != VerifiedFileRemoval.Removed)
                throw new IOException("Could not release the unpublished archive transfer marker.");
            root.Flush();
        }
        EntryIdentity? identity = null;
        try
        {
            using (var stream = root.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
            {
                identity = created;
                stream.Write(Encoding.ASCII.GetBytes(operation.ToString("N")));
                stream.Flush(flushToDisk: true);
            }
            verify();
            root.PublishNew(temporary, identity.Value, Name);
            identity = null;
            root.Flush();
        }
        finally
        {
            if (identity is { } created) root.RemoveTemporary(temporary, created);
        }
    }

    internal static void Clear(DirectoryHandle root, Guid operation, Action verify)
    {
        var current = Read(root, out var stamp);
        var temporary = Name + "-" + operation.ToString("N") + ".tmp";
        if (root.ObserveFile(temporary) is { } abandoned)
        {
            verify();
            if (root.RemoveVerifiedFile(temporary, abandoned) != VerifiedFileRemoval.Removed)
                throw new IOException("Could not release the unpublished archive transfer marker.");
            root.Flush();
        }
        if (current == null) return;
        if (current != operation) throw new IOException("The archive transfer marker changed.");
        verify();
        if (root.RemoveVerifiedFile(Name, stamp!.Value) != VerifiedFileRemoval.Removed)
            throw new IOException("Could not release the archive transfer marker.");
        root.Flush();
    }

    internal static Guid? Read(DirectoryHandle root, out FileStamp? stamp)
    {
        stamp = root.ObserveFile(Name);
        if (stamp == null) return null;
        if (stamp.Value.Size != 32) throw new IOException("Invalid archive transfer marker.");
        using var stream = root.OpenRegularFile(Name, FileMode.Open, FileAccess.Read, stamp.Value.Identity, out _);
        Span<byte> bytes = stackalloc byte[32];
        stream.ReadExactly(bytes);
        if (!Guid.TryParseExact(Encoding.ASCII.GetString(bytes), "N", out var id) || id == Guid.Empty ||
            root.ObserveOpenedFile(stream) != stamp || root.ObserveFile(Name) != stamp)
            throw new IOException("The archive transfer marker changed.");
        return id;
    }
}
