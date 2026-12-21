using System;
using System.IO;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.LocalArchive;

internal enum LocalTransferCheckpoint { Intent, Stage, CopyCreated, CopyWritten, CopiedBeforeSave, MovedBeforeSave, PartSaved, Published, Registered, ProviderCompleted, GuardCleared }

internal sealed record LocalTransferPending(string Description, bool Registered, bool Returning);

internal enum LocalTransferKind { External, Gog, Itch }

internal sealed record LocalTransferSource(LocalTransferKind Kind, string Root, EntryIdentity Identity, string? ArchiveId = null);

// Provider leases validate claims using their own manifest and receipt formats.
// Only the local archive coordinates the transfer and registers packages.
internal sealed class LocalTransferLease(DirectoryHandle root, Action verify, Action complete, Action dispose) : IDisposable
{
    internal DirectoryHandle Root => root;
    internal void Verify() => verify();
    internal void Complete() => complete();
    public void Dispose() => dispose();
}
