using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Services.ArchiveRemoval;

// Local and itch.io use this checksummed journal under their existing archive lease.
[JsonConverter(typeof(ArchiveManifestRemovalJson))]
internal sealed record ArchiveManifestRemoval(ArchiveRemovalPlan Selection, RemovalProgress Progress)
{
    internal bool IsValid(DownloadStore provider, string archive) => Selection is { Snapshot: not null, Key: not null } plan &&
        plan.Key.Provider == provider && plan.Key.Archive == archive && plan.CanPlan &&
        !plan.Files.IsDefaultOrEmpty && plan.Files.Length <= 256 &&
        plan.Files.All(file => file != null && SafePath(file.Name) && (file.Parent?.IsDirectory == true || file.Parent == null && file.Current == null && file.State == ArchiveFileState.Missing) &&
            Enum.IsDefined(file.State) && file.OtherOwners >= 0 && (!file.Exclusive || file.Current is { Identity.IsRegularFile: true })) &&
        plan.Files.DistinctBy(file => file.Name, StringComparer.OrdinalIgnoreCase).Count() == plan.Files.Length &&
        Progress is { Operation: var id, Workspace.IsDirectory: true } progress && id != Guid.Empty &&
        Enum.IsDefined(progress.Phase) && !progress.Parts.IsDefaultOrEmpty &&
        progress.Parts.All(part => part != null) &&
        plan.Files.Where(file => file.Exclusive).Select(file => file.Name).SequenceEqual(progress.Parts.Select(part => part.Name)) &&
        progress.Parts.All(part => part != null && Enum.IsDefined(part.State) && part.Original.Identity.IsRegularFile &&
            new ArchiveFileEvidence(plan.Files.Single(file => file.Name == part.Name).Current!.Value, true)
                .Matches(part.Original, plan.Snapshot.FileSystem == null ? ArchiveBinding.Exact : ArchiveBinding.Remounted) &&
            (part.State is RemovalStep.Pending or RemovalStep.Moving ? part.Captured == null : part.Captured != null)) &&
        (progress.Phase != RemovalPhase.Metadata || progress.Parts.All(part => part.State == RemovalStep.Removed));

    internal static bool SafePath(string path) => !string.IsNullOrEmpty(path) && !Path.IsPathRooted(path) &&
        !path.Contains('\\') && path.Split('/').All(name => name.Length > 0 && name is not ("." or "..") &&
            !name.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase) && !name.Any(char.IsControl));
}

internal sealed class ArchiveManifestRemovalJson : JsonConverter<ArchiveManifestRemoval>
{
    private sealed record Document(ArchiveRemovalPlan Selection, RemovalProgress Progress, string Checksum);

    public override ArchiveManifestRemoval Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var journalOptions = JournalOptions(options);
        var document = JsonSerializer.Deserialize<Document>(ref reader, journalOptions) ?? throw new JsonException();
        if (document.Checksum != Checksum(document.Selection, document.Progress, journalOptions)) throw new JsonException();
        return new(document.Selection, document.Progress);
    }

    public override void Write(Utf8JsonWriter writer, ArchiveManifestRemoval value, JsonSerializerOptions options)
    {
        var journalOptions = JournalOptions(options);
        JsonSerializer.Serialize(writer, new Document(value.Selection, value.Progress,
            Checksum(value.Selection, value.Progress, journalOptions)), journalOptions);
    }

    private static string Checksum(ArchiveRemovalPlan selection, RemovalProgress progress, JsonSerializerOptions options) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { selection, progress }, options)));

    // The local manifest omits optional null metadata. The shared GOG snapshot
    // also has required nullable observations, which the journal must preserve.
    private static JsonSerializerOptions JournalOptions(JsonSerializerOptions options) =>
        options.DefaultIgnoreCondition == JsonIgnoreCondition.Never ? options :
            new(options) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };
}

// A multi-directory adapter to the same executor used by GOG. Only exact
// selected names are opened; the private workspace has deterministic flat slots.
internal sealed class ArchiveManifestRemovalSession(DirectoryHandle root) : IDisposable
{
    private readonly Dictionary<string, DirectoryHandle> _parents = new(StringComparer.Ordinal);

    internal ArchiveRemovalSnapshot Snapshot(FileStamp manifest, FileStamp receipt) =>
        new(root.Identity, root.ReadUniqueMountId() ?? root.Identity.MountId, root.ReadExtFileSystemBinding(),
            root.ObserveDirectory(), manifest, receipt, null, null);

    internal ArchiveRemovalFile Observe(string path, ArchiveFileEvidence? recorded, EntryIdentity? recordedParent,
        Func<FileStamp, bool>? historical, ArchiveFileReferences references, string owner, bool entryPoint)
    {
        Require(ArchiveManifestRemoval.SafePath(path));
        DirectoryHandle parent;
        string name;
        try { (parent, name) = Source(path); }
        catch (DirectoryNotFoundException)
        {
            var missingOwners = references.OtherOwners(owner, path, null);
            return new(path, recorded ?? new(default, false), null,
                missingOwners == null ? ArchiveFileState.Unproven : ArchiveFileState.Missing, missingOwners ?? 0, entryPoint);
        }
        var binding = root.ReadExtFileSystemBinding() != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
        var file = ArchiveRemovalFile.Observe(parent, name, recorded, binding, 0, entryPoint);
        if (file.Current is { } actual &&
            (recordedParent is { } expected && !ArchiveFileEvidence.SameEntry(expected, parent.Identity, binding) ||
                recorded == null && historical?.Invoke(actual) != true))
            file = file with { State = ArchiveFileState.Changed };
        var owners = references.OtherOwners(owner, path, file.Current?.Identity);
        return file with { Name = path, OtherOwners = owners ?? 0, Parent = parent.Identity,
            State = owners == null ? ArchiveFileState.Unproven : file.State };
    }

    internal static ArchiveRemovalBlock BlockFor(ImmutableArray<ArchiveRemovalFile> files)
    {
        if (files.Any(file => file.State == ArchiveFileState.Unsafe)) return UnsafePath;
        if (files.Any(file => file.State == ArchiveFileState.Inaccessible)) return ReadFailure;
        if (files.Any(file => file.State == ArchiveFileState.Unproven)) return ConflictingAssignment;
        return None;
    }

    internal (ArchiveRemovalPlan Plan, ArchiveManifestRemoval Journal) Resume(ArchiveRemovalPlan plan,
        ArchiveManifestRemoval journal, ArchiveFileReferences references, IReadOnlyList<string> members)
    {
        var previous = journal.Selection;
        var snapshot = previous.Snapshot!;
        var current = plan.Snapshot!;
        var binding = current.FileSystem != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
        Require(previous.Key == plan.Key && previous.Registration == plan.Registration && previous.Revision == plan.Revision &&
            members.SequenceEqual(previous.Files.Select(file => file.Name)) && snapshot.FileSystem == current.FileSystem &&
            (binding == ArchiveBinding.Remounted || current.Mount == snapshot.Mount) &&
            ArchiveFileEvidence.SameEntry(snapshot.Root, current.Root, binding));
        var progress = journal.Progress;
        var slots = Slots(progress);
        var location = root.ReadEntry(progress.Folder, out _);
        Require(location == null ? progress.Phase is RemovalPhase.Metadata or RemovalPhase.Returning :
            ArchiveFileEvidence.SameEntry(progress.Workspace, location.Value, binding));
        using var work = location == null ? null : root.OpenChildDirectory(progress.Folder, location.Value);
        if (work != null) Require(work.ObserveDirectory().Mode == (UnixFileMode)448);
        var parts = progress.Parts.ToBuilder();
        var files = previous.Files.ToBuilder();
        var capturedCount = 0;
        var index = 0;
        var returning = progress.Phase == RemovalPhase.Returning;
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (file.Parent == null)
            {
                Require(file.Current == null && file.State == ArchiveFileState.Missing && ParentAbsent(file.Name) &&
                    references.OtherOwners(plan.Key.Package, file.Name, null) == file.OtherOwners);
                continue;
            }
            var (parent, name) = Source(file.Name);
            Require(ArchiveFileEvidence.SameEntry(file.Parent.Value, parent.Identity, binding));
            var observed = parent.ObserveFile(name);
            var owners = references.OtherOwners(plan.Key.Package, file.Name,
                file.Current?.Identity);
            Require(owners == file.OtherOwners || file.Current == null && owners == null && file.OtherOwners == 0);
            if (!file.Exclusive)
            {
                Require(Same(file.Current, observed, binding));
                files[i] = file with { Current = observed, Parent = parent.Identity };
                continue;
            }
            var part = parts[index];
            var slot = slots[file.Name];
            if (part.State == RemovalStep.Deleting && observed == null && work?.ObserveFile(slot) == null &&
                progress.Phase is RemovalPhase.Deleting or RemovalPhase.Returning)
            {
                returning = true;
                files[i] = file with { Current = null, State = ArchiveFileState.Missing, Parent = parent.Identity };
                index++;
                continue;
            }
            part = ReconcilePart(part, progress.Phase, parent, work, binding, name, slot);
            parts[index++] = part;
            if (part.State == RemovalStep.Captured) capturedCount++;
            var remaining = part.State == RemovalStep.Removed ? null : part.Captured ?? (FileStamp?)part.Original;
            files[i] = file with { Current = remaining, State = remaining == null ? ArchiveFileState.Missing : file.State, Parent = parent.Identity };
        }
        Require((work?.EnumerateNames().Count() ?? 0) == capturedCount &&
            (progress.Phase != RemovalPhase.Metadata || parts.All(part => part.State == RemovalStep.Removed)));
        progress = progress with { Workspace = location ?? progress.Workspace, Parts = parts.ToImmutable() };
        return (plan with { Files = files.ToImmutable(), Operation = progress.Operation, CanReturn = returning,
            Block = returning ? Uncertain : None, Removed = parts.Count(part => part.State == RemovalStep.Removed) },
            journal with { Progress = progress });
    }

    internal void Execute(ArchiveRemovalPlan plan, ArchiveManifestRemoval? pending,
        Action<ArchiveManifestRemoval> persist, Action<bool> finish, Action verify,
        Action<RemovalEvent, string> checkpoint)
    {
        var capturedNames = pending?.Selection.Files.Where(file => file.Exclusive).Select(file => file.Name)
            .ToHashSet(StringComparer.Ordinal);
        var parentGroups = plan.Files.GroupBy(file => Path.GetDirectoryName(file.Name) ?? "", StringComparer.Ordinal).ToArray();
        Verify();
        if (pending == null && !plan.Files.Any(file => file.Exclusive))
        {
            finish(false);
            return;
        }
        Require(!root.IsVolatileFileSystem());
        var id = pending?.Progress.Operation ?? Guid.NewGuid();
        var folder = RemovalProgress.WorkspaceName(id);
        using var work = pending == null ? CreateWorkspace(root, folder) :
            root.ReadEntry(folder, out _) is { } entry ? root.OpenChildDirectory(folder, entry) : null;
        var selection = pending?.Selection ?? plan with { Root = "" };
        var progress = pending?.Progress ?? new(id, work!.Identity, [.. plan.Files.Where(file => file.Exclusive)
            .Select(file => new RemovalPart(file.Name, file.Current!.Value))]);
        var slots = Slots(progress);
        root.Flush();
        work?.Flush();
        foreach (var parent in _parents.Values) parent.Flush();
        Persist(progress);
        if (work != null)
        {
            var executor = new ArchiveRemovalExecutor(root, work, Persist, VerifyWork, checkpoint,
                returnOnFailure: false, Source, name => slots[name]);
            if (plan.CanReturn) executor.ReturnRemaining(progress);
            else if (progress.Phase != RemovalPhase.Metadata) executor.Execute(progress, () => { });
            VerifyWork();
            Require(!work.EnumerateNames().Any());
            root.RemoveEmptyChildDirectory(folder, work.Identity);
            root.Flush();
        }
        Require(root.ReadEntry(folder, out _) == null);
        Verify();
        finish(plan.CanReturn);

        void Persist(RemovalProgress next)
        {
            persist(new(selection, next));
            progress = next;
        }

        void Verify()
        {
            verify();
            foreach (var group in parentGroups)
            {
                if (group.All(file => file.Parent == null))
                {
                    Require(group.All(file => file.Current == null && file.State == ArchiveFileState.Missing && ParentAbsent(file.Name)));
                    continue;
                }
                var (parent, _) = Source(group.First().Name);
                using var current = OpenParent(group.First().Name);
                Require(parent.Identity == current.Identity);
                foreach (var file in group)
                {
                    Require(parent.Identity == file.Parent);
                    if (capturedNames?.Contains(file.Name) != true && !file.Exclusive)
                        Require(parent.ObserveFile(Path.GetFileName(file.Name)) == file.Current);
                }
            }
        }

        void VerifyWork()
        {
            Verify();
            Require(work != null && root.ReadEntry(folder, out _) == work.Identity && work.ObserveDirectory().Mode == (UnixFileMode)448);
        }
    }

    private static bool Same(FileStamp? original, FileStamp? actual, ArchiveBinding binding) =>
        original == null ? actual == null : actual != null && new ArchiveFileEvidence(original.Value, true).Matches(actual.Value, binding);

    private static Dictionary<string, string> Slots(RemovalProgress progress) => progress.Parts.Select((part, index) =>
        (part.Name, Slot: "part-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        .ToDictionary(part => part.Name, part => part.Slot, StringComparer.Ordinal);

    private (DirectoryHandle Parent, string Name) Source(string path)
    {
        Require(ArchiveManifestRemoval.SafePath(path));
        var directory = Path.GetDirectoryName(path) ?? "";
        if (!_parents.TryGetValue(directory, out var parent))
            _parents.Add(directory, parent = OpenParent(path));
        return (parent, Path.GetFileName(path));
    }

    private bool ParentAbsent(string path)
    {
        try { using var parent = OpenParent(path); return false; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private DirectoryHandle OpenParent(string path)
    {
        var parent = root.Duplicate();
        try
        {
            foreach (var name in path.Split('/').SkipLast(1))
            {
                var next = parent.OpenChildDirectory(name, parent.ReadEntry(name, out _) ?? throw new DirectoryNotFoundException(path));
                parent.Dispose();
                parent = next;
            }
            return parent;
        }
        catch { parent.Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var parent in _parents.Values) parent.Dispose();
    }
}
