using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services;

/// <summary>
/// A full metadata restore owns both primary files once its prepared directory is renamed
/// into place. The caller must own the application lock and drain both persistence gates.
/// </summary>
internal sealed partial class MetadataRestoreTransaction(string dataRoot, Action<MetadataRestorePhase>? checkpoint = null)
{
    internal const string PendingDirectoryName = ".retromind-restore";
    internal const string PreparationDirectoryName = ".retromind-restore-preparing";
    private const string CommitJournal = "commit.json";
    private const string RollbackJournal = "rollback.json";
    private const int FormatVersion = 1;

    private readonly string _root = Path.GetFullPath(dataRoot);
    private string Pending => Path.Combine(_root, PendingDirectoryName);
    private string Preparation => Path.Combine(_root, PreparationDirectoryName);
    private RestoreFile Library => new(Path.Combine(_root, MediaDataService.FileName),
        Path.Combine(_root, "retromind_tree.tmp"), "library");
    private RestoreFile Settings => new(Path.Combine(_root, SettingsService.FileName),
        Path.Combine(_root, SettingsService.FileName + ".tmp"), "settings");

    internal static void RequireNoPending(string dataRoot)
    {
        if (MetadataFileStorage.Exists(Path.Combine(dataRoot, PendingDirectoryName)))
            throw new IOException("An unfinished metadata restore must be recovered before using the library or settings.");
    }

    internal async Task RestoreAsync(string libraryJson, string settingsJson)
    {
        RequireNoPending(_root);
        MediaDataService.ValidateSerializedLibrary(libraryJson);
        SettingsService.ValidateSerializedSettings(settingsJson);

        if (MetadataFileStorage.Exists(Preparation))
            CleanPreparation();
        Directory.CreateDirectory(Preparation);
        VerifyRestoreDirectory(Preparation);

        try
        {
            var library = await PrepareFileAsync(Library, libraryJson).ConfigureAwait(false);
            checkpoint?.Invoke(MetadataRestorePhase.Preparing);
            var settings = await PrepareFileAsync(Settings, settingsJson).ConfigureAwait(false);
            var journal = new RestoreJournal(FormatVersion, Guid.NewGuid(), library, settings);
            await MetadataFileStorage.WriteNewAsync(Path.Combine(Preparation, CommitJournal),
                JsonSerializer.Serialize(journal)).ConfigureAwait(false);
            LinuxFileSystemHelper.FlushDirectory(Preparation);

            // The one directory rename makes the journal and its immutable inputs visible together.
            Directory.Move(Preparation, Pending);
        }
        catch
        {
            TryCleanPreparation();
            throw;
        }

        try
        {
            LinuxFileSystemHelper.FlushDirectory(_root);
            checkpoint?.Invoke(MetadataRestorePhase.JournalPublished);
            ApplyPending(rollingBack: false);
        }
        catch (Exception restoreError)
        {
            try
            {
                // Persist the choice of direction before rolling back either primary.
                MetadataFileStorage.Publish(Path.Combine(Pending, CommitJournal), Path.Combine(Pending, RollbackJournal));
                LinuxFileSystemHelper.FlushDirectory(Pending);
                ApplyPending(rollingBack: true);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException(
                    "The metadata restore failed and could not roll back. Restart Retromind to recover the pending restore.",
                    restoreError, rollbackError);
            }

            throw;
        }
    }

    internal void Recover()
    {
        if (!MetadataFileStorage.Exists(Pending))
        {
            if (MetadataFileStorage.Exists(Preparation))
                TryCleanPreparation();
            return;
        }

        try
        {
            VerifyRestoreDirectory(Pending);
            var rollingBack = MetadataFileStorage.Exists(Path.Combine(Pending, RollbackJournal));
            ApplyPending(rollingBack);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new IOException($"Metadata restore recovery in '{Pending}' could not be completed. " +
                "Retromind cannot use this data directory until the transaction is recovered.", ex);
        }
    }

    private async Task<FileVersions> PrepareFileAsync(RestoreFile file, string json)
    {
        var next = file.Next(Preparation);
        await MetadataFileStorage.WriteNewAsync(next, json).ConfigureAwait(false);

        string? original = null;
        if (MetadataFileStorage.Exists(file.Primary))
        {
            var previous = file.Previous(Preparation);
            MetadataFileStorage.CopyNew(file.Primary, previous);
            original = Digest(previous);
        }
        return new FileVersions(Digest(next), original);
    }

    private void ApplyPending(bool rollingBack)
    {
        VerifyRestoreDirectory(Pending);
        var journal = ReadJournal(rollingBack);

        // Validate both files and both originals before modifying either primary.
        VerifyInputs(Library, journal.Library);
        VerifyInputs(Settings, journal.Settings);
        checkpoint?.Invoke(MetadataRestorePhase.BeforeLibraryPublication);

        ApplyFile(Library, journal.Library, rollingBack);
        checkpoint?.Invoke(MetadataRestorePhase.LibraryPublished);
        ApplyFile(Settings, journal.Settings, rollingBack);
        checkpoint?.Invoke(MetadataRestorePhase.BothPublished);

        if (!Matches(Library.Primary, journal.Library.Target(rollingBack)) ||
            !Matches(Settings.Primary, journal.Settings.Target(rollingBack)))
            throw new IOException("The primary metadata files do not match the restore journal.");

        LinuxFileSystemHelper.FlushDirectory(_root);
        Finish();
    }

    private RestoreJournal ReadJournal(bool rollingBack)
    {
        var selected = Path.Combine(Pending, rollingBack ? RollbackJournal : CommitJournal);
        var opposite = Path.Combine(Pending, rollingBack ? CommitJournal : RollbackJournal);
        if (MetadataFileStorage.Exists(opposite))
            throw new IOException("The metadata restore has conflicting journal entries.");

        using var stream = MetadataFileStorage.OpenRead(selected);
        if (stream.Length > 4 * 1024)
            throw new IOException("The metadata restore journal exceeds its format limit.");

        var journal = JsonSerializer.Deserialize<RestoreJournal>(stream);
        if (journal is not { Version: FormatVersion } || journal.Id == Guid.Empty ||
            !ValidVersions(journal.Library) || !ValidVersions(journal.Settings))
            throw new IOException("The metadata restore journal is missing valid file checksums or a transaction ID.");
        return journal;
    }

    private void VerifyInputs(RestoreFile file, FileVersions versions)
    {
        if (!Matches(file.Next(Pending), versions.Next) || !Matches(file.Previous(Pending), versions.Previous))
            throw new IOException($"The staged metadata for '{file.Name}' does not match the restore journal.");

        if (!Matches(file.Primary, versions.Next) && !Matches(file.Primary, versions.Previous))
            throw new IOException($"The primary metadata for '{file.Name}' has an unknown generation.");
    }

    private void ApplyFile(RestoreFile file, FileVersions versions, bool rollingBack)
    {
        var hash = versions.Target(rollingBack);
        if (Matches(file.Primary, hash))
            return;

        if (hash == null)
        {
            // The original file was absent. Only remove the new, recorded generation.
            if (!Matches(file.Primary, versions.Next))
                throw new IOException($"Could not verify the metadata to remove at '{file.Primary}'.");
            File.Delete(file.Primary);
        }
        else
        {
            var source = rollingBack ? file.Previous(Pending) : file.Next(Pending);
            try
            {
                MetadataFileStorage.PrepareTemporaryPath(file.Temporary);
                MetadataFileStorage.CopyNew(source, file.Temporary);
                if (!Matches(file.Temporary, hash))
                    throw new IOException($"Could not verify the prepared metadata at '{file.Temporary}'.");
                MetadataFileStorage.Publish(file.Temporary, file.Primary);
            }
            finally
            {
                MetadataFileStorage.TryDeleteTemporaryFile(file.Temporary);
            }
        }

        LinuxFileSystemHelper.FlushDirectory(_root);
    }

    private void Finish()
    {
        // Retire the entire journal at once after both hashes and the root directory are durable.
        Directory.Move(Pending, Preparation);
        try
        {
            LinuxFileSystemHelper.FlushDirectory(_root);
            checkpoint?.Invoke(MetadataRestorePhase.Cleanup);
            CleanPreparation();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The transaction's outcome is already durable. Leave the retired workspace for later.
        }
    }

    private void CleanPreparation()
    {
        VerifyRestoreDirectory(Preparation);
        foreach (var path in new[]
                 {
                     Library.Next(Preparation), Library.Previous(Preparation),
                     Settings.Next(Preparation), Settings.Previous(Preparation),
                     Path.Combine(Preparation, CommitJournal), Path.Combine(Preparation, RollbackJournal)
                 })
            MetadataFileStorage.PrepareTemporaryPath(path);
        Directory.Delete(Preparation);
    }

    private void TryCleanPreparation()
    {
        try { CleanPreparation(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void VerifyRestoreDirectory(string path)
    {
        // The data root itself may be reached through a portable directory alias.
        var rootEntry = LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(_root, "."));
        var entry = LinuxFileSystemHelper.ReadEntryIdentity(path);
        if (entry is not { IsDirectory: true } || entry.Value.MountId != rootEntry?.MountId)
            throw new IOException($"The metadata restore directory '{path}' is not a directory on the data filesystem.");
    }

    private static bool ValidVersions(FileVersions? version) =>
        version != null && IsDigest(version.Next) && (version.Previous == null || IsDigest(version.Previous));

    private static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    private static bool Matches(string path, string? hash) =>
        hash == null ? !MetadataFileStorage.Exists(path) :
        MetadataFileStorage.Exists(path) && string.Equals(Digest(path), hash, StringComparison.OrdinalIgnoreCase);

    private static string Digest(string path)
    {
        using var stream = MetadataFileStorage.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed record RestoreJournal(int Version, Guid Id, FileVersions Library, FileVersions Settings);

    private sealed record FileVersions(string Next, string? Previous)
    {
        internal string? Target(bool rollingBack) => rollingBack ? Previous : Next;
    }

    private readonly record struct RestoreFile(string Primary, string Temporary, string Name)
    {
        internal string Next(string directory) => Path.Combine(directory, Name + ".new");
        internal string Previous(string directory) => Path.Combine(directory, Name + ".previous");
    }
}

internal enum MetadataRestorePhase
{
    Preparing,
    JournalPublished,
    BeforeLibraryPublication,
    LibraryPublished,
    BothPublished,
    Cleanup
}
