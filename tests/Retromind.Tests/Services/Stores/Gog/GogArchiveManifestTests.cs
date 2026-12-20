using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Xunit.Abstractions;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveManifestTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RepeatedManifestAssignmentRequiresConfirmationOfTheVisiblePublication()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var settings = Confirm(root);
        var fail = true;
        var store = new GogArchiveManifestStore((step, name) =>
        {
            if (fail && step == GogArchiveManifestCheckpoint.BeforeDirectorySync && name == GogArchiveManifest.FileName)
                throw new IOException("Unable to synchronize the manifest directory.");
        });
        var assignment = new GogArchiveAssignment("123", "Game", "Game");
        var initial = await store.LoadAsync(settings);
        Assert.Equal(GogArchiveManifestWriteStatus.Uncertain, (await store.SaveAsync(settings, initial, assignment)).Status);
        var visible = await store.LoadAsync(settings);
        Assert.Equal(assignment, Assert.Single(visible.Assignments));
        Assert.Equal(GogArchiveManifestWriteStatus.Uncertain, (await store.SaveAsync(settings, visible, assignment)).Status);
        fail = false;
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await store.SaveAsync(settings, visible, assignment)).Status);
    }

    [Fact]
    public async Task AssignmentsPersistAcrossInstancesAndKeepOnlyArchiveMetadata()
    {
        using var root = new TemporaryDirectory();
        var original = root.CreateFile("archive/Collections/My own name/setup.exe", "game");
        var mod = root.CreateFile("archive/Collections/My own name/MOD.exe", "user");
        var other = root.CreateDirectory("archive", "Alternative");
        var library = root.CreateFile("local/retromind_tree.json", """[{"title":"Manually installed","path":"start.sh"}]""");
        using var localData = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("local", "app.AppImage")));
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore();
        var missing = await store.LoadAsync(settings);
        Assert.Equal(GogArchiveManifestStatus.Missing, missing.Status);
        Assert.False(File.Exists(Primary(root)));

        var saved = await Save(store, settings, missing, new("123", null, "Collections/My own name"));
        var dlc = await Save(store, settings, saved, new("124", "DLC", "Collections/My own name", "123"));
        var corrected = await Save(new GogArchiveManifestStore(), settings, dlc, new("123", "New official title", "Alternative"));
        var removed = await store.RemoveAsync(settings, corrected, "124");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, removed.Status);
        var reread = await new GogArchiveManifestStore().LoadAsync(settings);
        var entry = Assert.Single(reread.Assignments);
        Assert.Equal(new GogArchiveAssignment("123", "New official title", "Alternative"), entry);
        Assert.Equal(GogArchiveVolume.Validate(settings).ArchiveId, reread.ArchiveId);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Primary(root)));
        Assert.Equal(["archiveId", "assignments", "schemaVersion"],
            json.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        var serialized = json.RootElement.GetProperty("assignments").EnumerateArray().Single();
        Assert.Equal(["productId", "productTitle", "relativePath"],
            serialized.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("game", File.ReadAllText(original));
        Assert.Equal("user", File.ReadAllText(mod));
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.Equal("""[{"title":"Manually installed","path":"start.sh"}]""", File.ReadAllText(library));
        Assert.Equal(new[]
        {
            GogArchiveManifest.FileName, GogArchiveManifest.BackupName, GogArchiveManifest.LeaseName,
            GogArchiveVolume.MarkerName, "Alternative", "Collections"
        }.Order(StringComparer.Ordinal), Directory.EnumerateFileSystemEntries(root.GetPath("archive"))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    [InlineData("conflict")]
    public async Task PreviousValidManifestRequiresExplicitRestoration(string problem)
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore();
        var first = await Save(store, settings, await store.LoadAsync(settings), new("123", "Old title", "Game"));
        await Save(store, settings, first, new("123", "New title", "Game"));
        var backup = File.ReadAllBytes(Backup(root));
        var missing = problem == "missing";
        var broken = problem == "conflict"
            ? File.ReadAllText(Primary(root)).Replace("\"relativePath\": \"Game\"", "\"relativePath\": \"../Game\"", StringComparison.Ordinal)
            : "{";
        if (missing)
            File.Delete(Primary(root));
        else
            await File.WriteAllTextAsync(Primary(root), broken);
        var recoverable = await store.LoadAsync(settings);
        Assert.Equal(GogArchiveManifestStatus.Recoverable, recoverable.Status);
        Assert.Equal(problem switch
        {
            "missing" => GogArchiveManifestStatus.Missing,
            "conflict" => GogArchiveManifestStatus.Conflict,
            _ => GogArchiveManifestStatus.Damaged
        }, recoverable.RecoveryCause);
        Assert.Equal("Old title", Assert.Single(recoverable.Assignments).ProductTitle);
        Assert.Equal(!missing, File.Exists(Primary(root)));
        if (!missing)
            Assert.Equal(broken, File.ReadAllText(Primary(root)));
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked,
            (await store.SaveAsync(settings, recoverable, new("123", "Other title", "Game"))).Status);

        var restored = await store.RestoreAsync(settings, recoverable);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        Assert.Equal("Old title", Assert.Single((await store.LoadAsync(settings)).Assignments).ProductTitle);
        Assert.Equal(backup, File.ReadAllBytes(Backup(root)));
    }

    [Theory]
    [InlineData("bad-json")]
    [InlineData("new-schema")]
    [InlineData("duplicate-key")]
    [InlineData("duplicate-id")]
    [InlineData("conflicting-directory")]
    [InlineData("installer-fields")]
    [InlineData("other-archive")]
    public async Task InvalidAndUnknownDocumentsCannotBeReplacedByAssignment(string scenario)
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore();
        var ready = await Save(store, settings, await store.LoadAsync(settings), new("123", "First", "Game"));
        var valid = File.ReadAllText(Primary(root));
        if (scenario == "new-schema")
            File.Copy(Primary(root), Backup(root));
        var text = scenario switch
        {
            "new-schema" => valid.Replace("\"schemaVersion\": 2", "\"schemaVersion\": 99", StringComparison.Ordinal),
            "duplicate-key" => valid.Replace("\"schemaVersion\": 2", "\"schemaVersion\": 2, \"schemaVersion\": 2", StringComparison.Ordinal),
            "duplicate-id" => valid.Replace("\"assignments\": [", "\"assignments\": [ {\"productId\":\"123\",\"relativePath\":\"Game\"}, ",
                StringComparison.Ordinal),
            "conflicting-directory" => valid.Replace("\"assignments\": [", "\"assignments\": [ {\"productId\":\"456\",\"relativePath\":\"Game\"}, ",
                StringComparison.Ordinal),
            "installer-fields" => valid.Replace("\"relativePath\": \"Game\"", "\"relativePath\": \"Game\", \"files\": []", StringComparison.Ordinal),
            "other-archive" => valid.Replace(ready.ArchiveId!, Guid.NewGuid().ToString("N"), StringComparison.Ordinal),
            _ => "{"
        };
        await File.WriteAllTextAsync(Primary(root), text);

        var snapshot = await store.LoadAsync(settings);

        Assert.Equal(scenario switch
        {
            "new-schema" => GogArchiveManifestStatus.UnsupportedVersion,
            "duplicate-id" or "conflicting-directory" => GogArchiveManifestStatus.Conflict,
            "other-archive" => GogArchiveManifestStatus.ArchiveMismatch,
            _ => GogArchiveManifestStatus.Damaged
        }, snapshot.Status);
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked,
            (await store.SaveAsync(settings, snapshot, new("123", null, "Game"))).Status);
        Assert.Equal(text, await File.ReadAllTextAsync(Primary(root)));
    }

    [Theory]
    [InlineData("/absolute")]
    [InlineData("../outside")]
    [InlineData("same/../Game")]
    [InlineData("Game//nested")]
    [InlineData("Game/")]
    [InlineData("C:/absolute")]
    [InlineData("Game\\nested")]
    [InlineData("./Game")]
    [InlineData(".retromind-archive.lock")]
    [InlineData("Missing")]
    public async Task RejectsUnsafeNonCanonicalOrUnconfirmedFolderPaths(string path)
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game", "nested");
        var store = new GogArchiveManifestStore();
        var settings = Confirm(root);
        var missing = await store.LoadAsync(settings);

        var result = await store.SaveAsync(settings, missing, new("123", "Game", path));

        Assert.Equal(GogArchiveManifestWriteStatus.InvalidAssignment, result.Status);
        Assert.False(File.Exists(Primary(root)));
    }

    [Fact]
    public async Task SymlinkDirectoriesAndMetadataAreRejectedWithoutTouchingTheTarget()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var outside = root.CreateDirectory("outside");
        var original = root.CreateFile("outside/manifest.txt", "keep");
        Directory.CreateSymbolicLink(root.GetPath("archive", "Link"), outside);
        var store = new GogArchiveManifestStore();
        var settings = Confirm(root);
        var missing = await store.LoadAsync(settings);
        Assert.NotEqual(GogArchiveManifestWriteStatus.Saved,
            (await store.SaveAsync(settings, missing, new("123", "Game", "Link"))).Status);
        Assert.False(File.Exists(Primary(root)));

        File.CreateSymbolicLink(Primary(root), original);
        Assert.Equal(GogArchiveManifestStatus.Unavailable, (await store.LoadAsync(settings)).Status);
        Assert.Equal("keep", await File.ReadAllTextAsync(original));
        Assert.Equal(["manifest.txt"], Directory.EnumerateFileSystemEntries(outside).Select(Path.GetFileName));
    }

    [Fact]
    public async Task RenamedArchiveReopensAfterConfirmationAndReplacedVolumeDoesNotCreateAManifest()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var original = Confirm(root);
        var store = new GogArchiveManifestStore();
        var current = await Save(store, original, await store.LoadAsync(original), new("123", "Game", "Game"));
        Directory.Move(root.GetPath("archive"), root.GetPath("relocated"));
        Assert.Equal(GogArchiveManifestStatus.VolumeMissing, (await store.LoadAsync(original)).Status);

        Directory.CreateDirectory(root.GetPath("archive"));
        Assert.Equal(GogArchiveManifestStatus.VolumeDifferent, (await store.LoadAsync(original)).Status);
        Assert.NotEqual(GogArchiveManifestWriteStatus.Saved,
            (await store.SaveAsync(original, current, new("123", "Game", "Game"))).Status);
        Assert.Empty(Directory.GetFileSystemEntries(root.GetPath("archive")));

        var moved = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = root.GetPath("relocated") });
        var loaded = await store.LoadAsync(moved);
        Assert.Equal(GogArchiveManifestStatus.Ready, loaded.Status);
        Assert.Equal(current.ArchiveId, loaded.ArchiveId);
        Assert.Equal("Game", Assert.Single(loaded.Assignments).RelativePath);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale,
            (await store.SaveAsync(moved, current, new("123", "New name", "Game"))).Status);
    }

    [Fact]
    public async Task DirectoryPlannerKeepsManualPathsAndNeverAdoptsAnUnregisteredTitleFolder()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Hand named");
        root.CreateDirectory("archive", "Same_Title");
        root.CreateDirectory("archive", "Extra");
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await Save(store, settings, await store.LoadAsync(settings), new("123", "Old title", "Hand named"));
        snapshot = await Save(store, settings, snapshot, new("124", "DLC", "Extra", "123"));

        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.Registered, "Hand named"),
            await store.PlanDirectoryAsync(settings, new("123", "Changed title", null)));
        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.Registered, "Extra"),
            await store.PlanDirectoryAsync(settings, new("124", "Changed DLC", "123")));
        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.BaseProduct, "Hand named"),
            await store.PlanDirectoryAsync(settings, new("125", "Another DLC", "123")));
        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.New, "Same_Title (2)"),
            await store.PlanDirectoryAsync(settings, new("126", "Same Title", null)));
        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.New, "Untitled"),
            await store.PlanDirectoryAsync(settings, new("128", "Untitled", null)));
        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.New, "Future_Base"),
            await store.PlanDirectoryAsync(settings, new("130", "Future DLC", "131"), new("131", "Future Base", null)));
        Assert.Equal(GogArchiveDirectoryPlanKind.BaseProductNeeded,
            (await store.PlanDirectoryAsync(settings, new("130", "Future DLC", "131"))).Kind);
        root.CreateDirectory("archive", "Same_Title (2)");
        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.New, "Same_Title (3)"),
            await store.PlanDirectoryAsync(settings, new("126", "Same Title", null)));
        Assert.False(Directory.Exists(root.GetPath("archive", "Untitled")));
        Assert.False(Directory.Exists(root.GetPath("archive", "Future_Base")));

        // Let the mounted filesystem decide whether this spelling aliases the existing directory.
        var findsAlias = Directory.Exists(root.GetPath("archive", "same_title"));
        Assert.Equal(findsAlias ? "same_title (3)" : "same_title",
            (await store.PlanDirectoryAsync(settings, new("127", "same_title", null))).RelativePath);
        await Save(store, settings, snapshot, new("136", "Explicit assignment", "Same_Title"));
        Assert.Equal(findsAlias ? "same_title (3)" : "same_title",
            (await store.PlanDirectoryAsync(settings, new("127", "same_title", null))).RelativePath);
    }

    [Fact]
    public async Task AFolderWithoutAnExplicitVolumeConfirmationDoesNotCreateMetadata()
    {
        using var root = new TemporaryDirectory();
        var archive = root.CreateDirectory("archive");
        root.CreateDirectory("archive", "Game");
        var store = new GogArchiveManifestStore();
        var settings = new DownloadSettings { GogArchiveDirectory = archive };
        var opened = await store.LoadAsync(settings);

        Assert.Equal(GogArchiveManifestStatus.Unconfirmed, opened.Status);
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked,
            (await store.SaveAsync(settings, opened, new("123", null, "Game"))).Status);
        Assert.Equal(["Game"], Directory.EnumerateFileSystemEntries(archive).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("backup-write")]
    [InlineData("backup-sync")]
    [InlineData("primary-write")]
    [InlineData("primary-rename")]
    [InlineData("primary-sync")]
    public async Task WriteAndSyncFailuresPreserveAPreviousValidState(string failure)
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore();
        var saved = await Save(store, settings, await store.LoadAsync(settings), new("123", "Before", "Game"));
        var initial = File.ReadAllBytes(Primary(root));
        var failing = new GogArchiveManifestStore((phase, name) =>
        {
            var target = failure.StartsWith("backup", StringComparison.Ordinal)
                ? GogArchiveManifest.BackupName : GogArchiveManifest.FileName;
            var point = failure.EndsWith("write", StringComparison.Ordinal) ? GogArchiveManifestCheckpoint.BeforeFileSync :
                        failure.EndsWith("rename", StringComparison.Ordinal) ? GogArchiveManifestCheckpoint.BeforeRename :
                        GogArchiveManifestCheckpoint.BeforeDirectorySync;
            if (phase == point && name == target)
                throw new IOException("Synthetic archive publication failure");
        });

        var result = await failing.SaveAsync(settings, saved, new("123", "After", "Game"));

        if (failure == "primary-sync")
        {
            Assert.Equal(GogArchiveManifestWriteStatus.Uncertain, result.Status);
            Assert.Equal(initial, File.ReadAllBytes(Backup(root)));
            Assert.Equal("After", Assert.Single((await store.LoadAsync(settings)).Assignments).ProductTitle);
        }
        else
        {
            Assert.Equal(GogArchiveManifestWriteStatus.Failed, result.Status);
            Assert.Equal(initial, File.ReadAllBytes(Primary(root)));
        }
        Assert.Empty(Directory.EnumerateFiles(root.GetPath("archive"), "*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task TargetReplacementDuringPublicationCannotCommitAnAssignmentToASymlink()
    {
        using var root = new TemporaryDirectory();
        var selected = root.CreateDirectory("archive", "Game");
        var foreign = root.CreateDirectory("foreign");
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore((phase, name) =>
        {
            if (phase == GogArchiveManifestCheckpoint.BeforeRename && name == GogArchiveManifest.FileName)
            {
                Directory.Move(selected, root.GetPath("original"));
                Directory.CreateSymbolicLink(selected, foreign);
            }
        });
        var result = await store.SaveAsync(settings, await store.LoadAsync(settings), new("123", null, "Game"));
        Assert.Equal(GogArchiveManifestWriteStatus.Failed, result.Status);
        Assert.False(File.Exists(Primary(root)));
        Assert.Empty(Directory.GetFileSystemEntries(foreign));
    }

    [Fact]
    public async Task MetadataOnlyLoadingDoesNotOpenAnyInstallerOrModFiles()
    {
        using var root = new TemporaryDirectory();
        var settings = Confirm(root);
        var files = new List<string>();
        var store = new GogArchiveManifestStore();
        var snapshot = await store.LoadAsync(settings);
        for (var index = 0; index < 12; index++)
        {
            var dir = "Game" + index;
            files.Add(root.CreateFile($"archive/{dir}/installer.exe", "synthetic"));
            files.Add(root.CreateFile($"archive/{dir}/MOD.exe", "mod"));
            snapshot = await Save(store, settings, snapshot, new((100 + index).ToString(), $"Game {index}", dir));
        }
        using var monitor = new OpenMonitor(files);
        var time = Stopwatch.StartNew();

        var loaded = await new GogArchiveManifestStore().LoadAsync(settings);

        time.Stop();
        Assert.Equal(12, loaded.Assignments.Length);
        Assert.False(monitor.HasActivity());
        Assert.Equal("synthetic", await File.ReadAllTextAsync(files[0]));
        Assert.True(monitor.HasActivity());
        output.WriteLine($"Manifest load for 12 mappings in {time.Elapsed.TotalMilliseconds:F2} ms; zero inotify opens on 24 payload files. Positive control recorded a payload open.");
    }

    [Fact]
    public async Task PrivateMount_ManifestRejectsNestedMountsAndAReplacedRoot()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        var mountpoint = root.CreateDirectory("archive");
        var original = root.CreateDirectory("original");
        var other = root.CreateDirectory("other");
        var outside = root.CreateDirectory("foreign");
        Directory.CreateDirectory(Path.Combine(original, "Child"));
        MountCommand("mount", "--bind", original, mountpoint);
        DownloadSettings settings;
        try
        {
            settings = Confirm(root);
            var store = new GogArchiveManifestStore();
            var initial = await store.LoadAsync(settings);
            MountCommand("mount", "--bind", outside, Path.Combine(mountpoint, "Child"));
            try
            {
                var result = await store.SaveAsync(settings, initial, new("123", "Game", "Child"));
                Assert.NotEqual(GogArchiveManifestWriteStatus.Saved, result.Status);
                Assert.False(File.Exists(Primary(root)));
                Assert.Empty(Directory.GetFileSystemEntries(outside));
            }
            finally { MountCommand("umount", Path.Combine(mountpoint, "Child")); }
            await Save(store, settings, initial, new("123", "Game", "Child"));
        }
        finally { MountCommand("umount", mountpoint); }

        var reopened = new GogArchiveManifestStore();
        Assert.Equal(GogArchiveManifestStatus.VolumeMissing, (await reopened.LoadAsync(settings)).Status);
        MountCommand("mount", "--bind", other, mountpoint);
        try
        {
            Assert.Equal(GogArchiveManifestStatus.VolumeDifferent, (await reopened.LoadAsync(settings)).Status);
            Assert.Empty(Directory.GetFileSystemEntries(other));
        }
        finally { MountCommand("umount", mountpoint); }
        MountCommand("mount", "--bind", original, mountpoint);
        try { Assert.Single((await reopened.LoadAsync(settings)).Assignments); }
        finally { MountCommand("umount", mountpoint); }
    }

    internal static void MountCommand(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(5000) && process.ExitCode == 0, error);
    }

    internal static DownloadSettings Confirm(TemporaryDirectory root) =>
        GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = root.GetPath("archive") });

    internal static string Primary(TemporaryDirectory root) => root.GetPath("archive", GogArchiveManifest.FileName);

    internal static string Backup(TemporaryDirectory root) => root.GetPath("archive", GogArchiveManifest.BackupName);

    internal static async Task<GogArchiveManifestSnapshot> Save(GogArchiveManifestStore store, DownloadSettings settings,
        GogArchiveManifestSnapshot snapshot, GogArchiveAssignment assignment)
    {
        var write = await store.SaveAsync(settings, snapshot, assignment);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, write.Status);
        return Assert.IsType<GogArchiveManifestSnapshot>(write.Snapshot);
    }

    internal sealed class OpenMonitor : IDisposable
    {
        private readonly int _fd = InotifyInit(0x80000); // IN_CLOEXEC
        private readonly Dictionary<int, string> _paths = [];

        internal OpenMonitor(IEnumerable<string> paths, bool writesOnly = false)
        {
            Assert.True(_fd >= 0);
            try
            {
                foreach (var path in paths)
                {
                    // A close event between opens prevents inotify from coalescing repeated reads.
                    // For mutation checks watch both directories and files, including transient names.
                    var watch = InotifyWatch(_fd, path, writesOnly ? 0xFCEU : 0x20 | 0x10); // IN_OPEN | IN_CLOSE_NOWRITE
                    Assert.True(watch >= 0);
                    _paths.Add(watch, path);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool HasActivity()
        {
            var poll = new PollDescriptor { FileDescriptor = _fd, Events = 1 };
            return Poll(ref poll, 1, 0) switch { 0 => false, 1 => true, _ => throw new IOException("inotify poll failed") };
        }

        internal IReadOnlyDictionary<string, int> CountOpens()
        {
            var opens = _paths.Values.ToDictionary(path => path, _ => 0, StringComparer.Ordinal);
            var buffer = new byte[4096];
            while (HasActivity())
            {
                var length = (int)Read(_fd, buffer, (nuint)buffer.Length);
                Assert.True(length > 0);
                for (var offset = 0; offset < length; offset += 16 + BitConverter.ToInt32(buffer, offset + 12))
                {
                    var mask = BitConverter.ToUInt32(buffer, offset + 4);
                    Assert.Equal(0U, mask & 0x4000); // IN_Q_OVERFLOW
                    if ((mask & 0x20) != 0)
                        opens[_paths[BitConverter.ToInt32(buffer, offset)]]++;
                }
            }
            return opens;
        }

        public void Dispose() => Close(_fd);

        [StructLayout(LayoutKind.Sequential)]
        private struct PollDescriptor
        {
            internal int FileDescriptor;
            internal short Events;
            internal short ReturnedEvents;
        }

        [DllImport("libc", EntryPoint = "inotify_init1", SetLastError = true)]
        private static extern int InotifyInit(int flags);

        [DllImport("libc", EntryPoint = "inotify_add_watch", SetLastError = true)]
        private static extern int InotifyWatch(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mask);

        [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
        private static extern int Poll(ref PollDescriptor descriptors, nuint count, int timeout);

        [DllImport("libc", EntryPoint = "close")]
        private static extern int Close(int fd);

        [DllImport("libc", EntryPoint = "read", SetLastError = true)]
        private static extern nint Read(int fd, [Out] byte[] buffer, nuint count);
    }
}
