using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchStagingCleanupTests
{
    [Fact]
    public void F28E_RemovedDefaultLegacyDirectoryOnOriginalDataVolumeIsAlreadyClean()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, legacy: true, defaultTarget: true);
        var target = new ItchInstallation(temp.RootPath, job).Target();
        temp.CreateDirectory("State", "Downloads", "Itch");
        Directory.Delete(target.Path, recursive: true);
        var replacement = temp.CreateFile("Library/Games/CurrentGame/save.txt", "current game data");

        new ItchInstallation(temp.RootPath, job).ReleaseStaging();

        Assert.False(Directory.Exists(target.Path));
        Assert.Equal("current game data", File.ReadAllText(replacement));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28E_OwnedWorkIsReleasedWithoutTouchingTheReplacementInstallation(bool legacy)
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, legacy);
        var installation = new ItchInstallation(temp.RootPath, job);
        var target = installation.Target();
        var work = legacy ? CreateOwnedWork(Path.Combine(target.Path, $".download-{job.Id:N}"), job.Id) :
            (await installation.OpenWorkAsync(target, CancellationToken.None)).Path;
        File.WriteAllText(Path.Combine(work, "package"), "installer");
        var game = Path.Combine(target.Path, installation.FinalName, "save.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(game)!);
        File.WriteAllText(game, "replacement save");

        installation.ReleaseStaging();
        installation.ReleaseStaging();

        Assert.False(Directory.Exists(work));
        Assert.Equal("replacement save", File.ReadAllText(game));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("different-device")]
    [InlineData("replaced")]
    [InlineData("replaced-default")]
    [InlineData("marker")]
    [InlineData("corrupt-marker")]
    [InlineData("symlink")]
    public void F28E_UnconfirmedLegacyTargetRemainsProtected(string scenario)
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, true, defaultTarget: scenario is "different-device" or "replaced-default");
        var target = new ItchInstallation(temp.RootPath, job).Target();
        var work = CreateOwnedWork(Path.Combine(target.Path, $".download-{job.Id:N}"), job.Id);
        File.WriteAllText(Path.Combine(work, "package"), "old installer");
        temp.CreateDirectory("State", "Downloads", "Itch");
        var detached = temp.GetPath("detached");
        var marker = Path.Combine(target.Path, ".retromind-target.json");
        var savedMarker = File.ReadAllText(marker);
        if (scenario == "marker")
            File.WriteAllText(marker, JsonSerializer.Serialize(new { Id = Guid.NewGuid() }));
        else if (scenario == "corrupt-marker")
            File.WriteAllText(marker, "{");
        else
        {
            Directory.Move(target.Path, detached);
            if (scenario is "replaced" or "replaced-default")
                CreateOwnedWork(Path.Combine(target.Path, $".download-{job.Id:N}"), Guid.NewGuid());
            if (scenario == "symlink")
                Directory.CreateSymbolicLink(target.Path, detached);
            if (scenario == "different-device")
                job = job with { Itch = job.Itch! with { DeviceMinor = job.Itch.DeviceMinor + 1 } };
            work = Path.Combine(detached, Path.GetFileName(work));
        }

        Assert.Equal(scenario == "corrupt-marker" ? ItchFailure.Storage : ItchFailure.TargetUnavailable,
            Assert.Throws<ItchException>(() => new ItchInstallation(temp.RootPath, job).ReleaseStaging()).Failure);
        Assert.Equal("old installer", File.ReadAllText(Path.Combine(work, "package")));
        if (scenario == "different-device") return;
        if (scenario is "marker" or "corrupt-marker") File.WriteAllText(marker, savedMarker);
        else
        {
            if (scenario is "replaced" or "replaced-default") Directory.Delete(target.Path, recursive: true);
            if (scenario == "symlink") Directory.Delete(target.Path);
            Directory.Move(detached, target.Path);
            work = Path.Combine(target.Path, Path.GetFileName(work));
        }
        new ItchInstallation(temp.RootPath, job).ReleaseStaging();
        Assert.False(Directory.Exists(work));
    }

    [Theory]
    [InlineData("wrong-owner")]
    [InlineData("foreign-file")]
    [InlineData("linked-package")]
    [InlineData("linked-work")]
    [InlineData("corrupt-owner")]
    public void F28E_ForeignOrContradictorySharedStagingIsNotAcknowledged(string scenario)
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, false);
        var shared = temp.CreateDirectory("State", "Downloads", "Itch");
        var path = Path.Combine(shared, job.Id.ToString("N"));
        var foreign = temp.CreateFile("outside.txt", "foreign content");
        if (scenario == "linked-work")
        {
            var other = CreateOwnedWork(temp.GetPath("other"), job.Id);
            File.WriteAllText(Path.Combine(other, "package"), "outside package");
            Directory.CreateSymbolicLink(path, other);
        }
        else
        {
            CreateOwnedWork(path, scenario == "wrong-owner" ? Guid.NewGuid() : job.Id);
            if (scenario == "corrupt-owner") File.WriteAllText(Path.Combine(path, "owner.json"), "{");
            if (scenario == "linked-package") File.CreateSymbolicLink(Path.Combine(path, "package"), foreign);
            else File.WriteAllText(Path.Combine(path, "foreign.txt"), "foreign content");
        }

        var installation = new ItchInstallation(temp.RootPath, job);
        if (scenario is "linked-package" or "linked-work") Assert.ThrowsAny<IOException>(installation.ReleaseStaging);
        else Assert.Equal(scenario == "corrupt-owner" ? ItchFailure.Storage : ItchFailure.TargetOccupied,
            Assert.Throws<ItchException>(installation.ReleaseStaging).Failure);
        Assert.Equal("foreign content", File.ReadAllText(foreign));
        Assert.True(Directory.Exists(path));
        if (scenario == "linked-work") Assert.Equal("outside package", File.ReadAllText(temp.GetPath("other", "package")));
        else if (scenario == "linked-package") Assert.True(File.Exists(Path.Combine(path, "package")));
        else Assert.Equal("foreign content", File.ReadAllText(Path.Combine(path, "foreign.txt")));
    }

    [Fact]
    public void F28E_SharedCandidateStillRequiresItsConfirmedTarget()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, false);
        var target = new ItchInstallation(temp.RootPath, job).Target();
        var candidate = Directory.CreateDirectory(Path.Combine(target.Path, $".extract-{job.Id:N}-{Guid.NewGuid():N}"));
        var identity = LinuxFileSystemHelper.ReadEntryIdentity(candidate.FullName)!.Value;
        var work = CreateOwnedWork(temp.GetPath("State", "Downloads", "Itch", job.Id.ToString("N")), job.Id);
        File.WriteAllText(Path.Combine(work, "candidate.json"), JsonSerializer.Serialize(new { Name = candidate.Name, identity.Inode }));
        Directory.Move(target.Path, temp.GetPath("detached"));
        Assert.Equal(ItchFailure.TargetUnavailable,
            Assert.Throws<ItchException>(() => new ItchInstallation(temp.RootPath, job).ReleaseStaging()).Failure);
        Assert.True(File.Exists(Path.Combine(work, "candidate.json")));
        Directory.Move(temp.GetPath("detached"), target.Path);
        new ItchInstallation(temp.RootPath, job).ReleaseStaging();
        Assert.False(Directory.Exists(candidate.FullName));
        Assert.False(Directory.Exists(work));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28E_DamagedCandidateRecordDoesNotStopIndependentCleanup(bool missingName)
    {
        using var temp = new TemporaryDirectory();
        var damaged = MakeJob(temp, false);
        var work = CreateOwnedWork(temp.GetPath("State", "Downloads", "Itch", damaged.Id.ToString("N")), damaged.Id);
        var record = Path.Combine(work, "candidate.json");
        var content = missingName ? "{\"Inode\":1}" : JsonSerializer.Serialize(new { Name = $".extract-{damaged.Id:N}-{Guid.NewGuid():N}", Inode = 0 });
        File.WriteAllText(record, content);
        var independent = MakeJob(temp, false, defaultTarget: true);
        var otherWork = CreateOwnedWork(temp.GetPath("State", "Downloads", "Itch", independent.Id.ToString("N")), independent.Id);
        SavePending(temp, damaged, independent);
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), errors, new ItchCleanupTestClock(), itchDataRoot: temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("No installer is expected."));
        try
        {
            await UntilAsync(() => Pending(temp) == 1 && errors.Reports.Count != 0);
            Assert.False(manager.PersistenceFailed);
            Assert.Equal(content, File.ReadAllText(record));
            Assert.False(Directory.Exists(otherWork));
            var failure = Assert.Single(errors.Reports);
            Assert.Equal("Storage", failure.Context!["ItchFailure"]);
            Assert.Equal("InstallCandidate", failure.Context["CleanupPhase"]);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public async Task F28E_RetryIsPerJobAndLogsOnlyChangedFailures()
    {
        using var temp = new TemporaryDirectory();
        var blocked = MakeJob(temp, true);
        var target = new ItchInstallation(temp.RootPath, blocked).Target();
        var detached = temp.GetPath("detached");
        Directory.Move(target.Path, detached);
        var independent = MakeJob(temp, false, defaultTarget: true);
        var work = CreateOwnedWork(temp.GetPath("State", "Downloads", "Itch", independent.Id.ToString("N")), independent.Id);
        File.WriteAllText(Path.Combine(work, "package"), "installer");
        SavePending(temp, blocked, independent);
        var clock = new ItchCleanupTestClock();
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), errors, clock, itchDataRoot: temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("No installer is expected."));
        try
        {
            await UntilAsync(() => Pending(temp) == 1 && clock.NextDue > clock.GetUtcNow());
            Assert.False(Directory.Exists(work));
            var first = Assert.Single(errors.Reports);
            Assert.Equal("TargetUnavailable", first.Context!["ItchFailure"]);
            Assert.Equal("LegacyTarget", first.Context["CleanupPhase"]);
            var start = clock.GetUtcNow();
            Assert.Equal(start.AddMinutes(2), clock.NextDue);
            clock.AdvanceTo(start.AddMinutes(1));
            manager.ToggleQueuePause();
            Assert.True(manager.Enqueue("new-game", DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "102", itch: independent.Itch));
            var fresh = Assert.Single(manager.Snapshot()).Job;
            var freshWork = CreateOwnedWork(temp.GetPath("State", "Downloads", "Itch", fresh.Id.ToString("N")), fresh.Id);
            Assert.True(manager.Change(fresh.Id, DownloadAction.Cancel));
            await UntilAsync(() => Pending(temp) == 1 && !Directory.Exists(freshWork));
            await UntilAsync(() => clock.NextDue > clock.GetUtcNow());
            Assert.Equal(start.AddMinutes(2), clock.NextDue);
            Assert.Single(errors.Reports);

            clock.AdvanceTo(start.AddMinutes(2));
            await UntilAsync(() => clock.NextDue > clock.GetUtcNow());
            Assert.Equal(start.AddMinutes(6), clock.NextDue);
            Assert.Single(errors.Reports);

            Directory.Move(detached, target.Path);
            var foreign = CreateOwnedWork(Path.Combine(target.Path, $".download-{blocked.Id:N}"), Guid.NewGuid());
            File.WriteAllText(Path.Combine(foreign, "package"), "keep foreign");
            clock.AdvanceTo(start.AddMinutes(6));
            await UntilAsync(() => clock.NextDue > clock.GetUtcNow() && errors.Reports.Count == 2);
            var changed = errors.Reports.Last();
            Assert.Equal("TargetOccupied", changed.Context!["ItchFailure"]);
            Assert.Equal("LegacyStaging", changed.Context["CleanupPhase"]);
            Assert.Equal("3", changed.Context["Attempt"]);
            Assert.Equal("keep foreign", File.ReadAllText(Path.Combine(foreign, "package")));
            Assert.Equal(start.AddMinutes(14), clock.NextDue);
            Directory.Delete(foreign, recursive: true);
            clock.AdvanceTo(start.AddMinutes(14));
            await UntilAsync(() => Pending(temp) == 0);
            clock.AdvanceTo(start.AddDays(1));
            Assert.Equal(2, errors.Reports.Count);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        using var store = new DownloadQueueStore(temp.GetPath("State", "downloads.json"));
        Assert.Empty(store.Load().PendingItchCleanup!);
    }

    [Fact]
    public async Task F28E_CompletionSaveFailureAndHistoricalRestartKeepTheInstallationUntouched()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, true, defaultTarget: true);
        var target = new ItchInstallation(temp.RootPath, job).Target();
        var work = CreateOwnedWork(Path.Combine(target.Path, $".download-{job.Id:N}"), job.Id);
        File.WriteAllText(Path.Combine(work, "package"), "installer");
        var save = temp.CreateFile("Library/Games/CurrentGame/save.txt", "current game data");
        SavePending(temp, job);
        var path = temp.GetPath("State", "downloads.json");
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System,
            checkpoint => { if (checkpoint == DownloadQueueCheckpoint.BeforeDirectorySync) throw new IOException("Interrupted queue acknowledgement"); }, temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("No installer is expected."));
        try
        {
            await UntilAsync(() => manager.PersistenceFailed);
            Assert.False(Directory.Exists(work));
        }
        finally { await manager.StopAsync(); manager.Release(); }
        // A crash before publishing the replacement queue can leave the old record.
        // Recreate that exact persisted state and verify that the cleanup is idempotent.
        SavePending(temp, job);
        Directory.Delete(target.Path, recursive: true);
        var errors = new RecordingErrorService();
        manager = new DownloadManagerService(path, errors, TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("No installer is expected."));
        try { await UntilAsync(() => Pending(temp) == 0); }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.Empty(errors.Reports);
        Assert.Equal("current game data", File.ReadAllText(save));
    }

    [Fact]
    public async Task F28E_BlockedJobIsReconsideredAfterRestartAndMediumReturns()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, true);
        var target = new ItchInstallation(temp.RootPath, job).Target();
        var work = CreateOwnedWork(Path.Combine(target.Path, $".download-{job.Id:N}"), job.Id);
        File.WriteAllText(Path.Combine(work, "package"), "installer");
        Directory.Move(target.Path, temp.GetPath("detached"));
        SavePending(temp, job);
        var path = temp.GetPath("State", "downloads.json");
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(path, errors, new ItchCleanupTestClock(), itchDataRoot: temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("No installer is expected."));
        try { await UntilAsync(() => errors.Reports.Count == 1); }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.Equal(1, Pending(temp));
        Directory.Move(temp.GetPath("detached"), target.Path);
        manager = new DownloadManagerService(path, errors, new ItchCleanupTestClock(), itchDataRoot: temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("No installer is expected."));
        try { await UntilAsync(() => Pending(temp) == 0); }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.False(Directory.Exists(work));
        Assert.Single(errors.Reports);
    }

    [Fact]
    public async Task F28E_BackoffReachesBoundedIntervalAndSuccessfulReleaseStopsRetries()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, true);
        var target = new ItchInstallation(temp.RootPath, job).Target();
        Directory.Move(target.Path, temp.GetPath("detached"));
        SavePending(temp, job);
        var clock = new ItchCleanupTestClock();
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), errors, clock, itchDataRoot: temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("No installer is expected."));
        try
        {
            foreach (var minutes in new[] { 2, 4, 8, 16, 32, 60, 60 })
            {
                await UntilAsync(() => clock.NextDue > clock.GetUtcNow());
                Assert.Equal(clock.GetUtcNow().AddMinutes(minutes), clock.NextDue);
                Assert.Single(errors.Reports);
                clock.AdvanceTo(clock.NextDue!.Value);
            }
            await UntilAsync(() => clock.NextDue > clock.GetUtcNow());
            Directory.Move(temp.GetPath("detached"), target.Path);
            clock.AdvanceTo(clock.NextDue!.Value);
            await UntilAsync(() => Pending(temp) == 0 && clock.NextDue == null);
            clock.AdvanceTo(clock.GetUtcNow().AddDays(1));
            manager.UpdateSettings(new());
            Assert.Single(errors.Reports);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.Equal(0, Pending(temp));
    }

    [Fact]
    public void F28E_PrivateMount_LegacyCleanupResumesOnlyOnItsOriginalTarget()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var temp = new TemporaryDirectory();
        var original = temp.CreateDirectory("original");
        var spare = temp.CreateDirectory("spare");
        var mount = temp.CreateDirectory("external");
        var mounted = false;
        try
        {
            Bind(original);
            var job = MakeJob(temp, true);
            var work = CreateOwnedWork(Path.Combine(mount, $".download-{job.Id:N}"), job.Id);
            File.WriteAllText(Path.Combine(work, "package"), "old installer");
            Unbind();
            Assert.Throws<ItchException>(() => new ItchInstallation(temp.RootPath, job).ReleaseStaging());
            Bind(spare);
            var foreign = CreateOwnedWork(Path.Combine(mount, $".download-{job.Id:N}"), Guid.NewGuid());
            File.WriteAllText(Path.Combine(foreign, "package"), "foreign installer");
            Assert.Throws<ItchException>(() => new ItchInstallation(temp.RootPath, job).ReleaseStaging());
            Assert.Equal("foreign installer", File.ReadAllText(Path.Combine(foreign, "package")));
            Unbind();
            Bind(original);
            new ItchInstallation(temp.RootPath, job).ReleaseStaging();
            Assert.False(Directory.Exists(work));
            Assert.Equal("foreign installer", File.ReadAllText(Path.Combine(spare, Path.GetFileName(foreign), "package")));
        }
        finally { if (mounted) Unbind(); }

        void Bind(string source) { Gog.GogArchiveManifestTests.MountCommand("mount", "--bind", source, mount); mounted = true; }
        void Unbind() { Gog.GogArchiveManifestTests.MountCommand("umount", mount); mounted = false; }
    }

    [Fact]
    public void F28E_PrivateMount_MissingDefaultTargetOnAnotherFilesystemIsNotAlreadyClean()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var temp = new TemporaryDirectory();
        var medium = temp.CreateDirectory("medium");
        var target = temp.CreateDirectory("Library", "itchio");
        var mediumMounted = false;
        var targetMounted = false;
        try
        {
            Gog.GogArchiveManifestTests.MountCommand("mount", "-t", "tmpfs", "-o", "size=1m", "tmpfs", medium);
            mediumMounted = true;
            Bind();
            var job = MakeJob(temp, true, defaultTarget: true);
            var work = CreateOwnedWork(Path.Combine(target, $".download-{job.Id:N}"), job.Id);
            File.WriteAllText(Path.Combine(work, "package"), "installer on separate volume");
            Unbind();
            Directory.Delete(target);
            Assert.Equal(ItchFailure.TargetUnavailable,
                Assert.Throws<ItchException>(() => new ItchInstallation(temp.RootPath, job).ReleaseStaging()).Failure);
            Assert.Equal("installer on separate volume", File.ReadAllText(Path.Combine(medium, Path.GetFileName(work), "package")));
            Directory.CreateDirectory(target);
            Bind();
            new ItchInstallation(temp.RootPath, job).ReleaseStaging();
            Assert.False(Directory.Exists(work));
        }
        finally
        {
            if (targetMounted) Unbind();
            if (mediumMounted) Gog.GogArchiveManifestTests.MountCommand("umount", medium);
        }

        void Bind() { Gog.GogArchiveManifestTests.MountCommand("mount", "--bind", medium, target); targetMounted = true; }
        void Unbind() { Gog.GogArchiveManifestTests.MountCommand("umount", target); targetMounted = false; }
    }

    private static string CreateOwnedWork(string path, Guid job)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "owner.json"), JsonSerializer.Serialize(new { Job = job }));
        return path;
    }

    internal static DownloadJob MakeJob(TemporaryDirectory temp, bool legacy, bool defaultTarget = false)
    {
        temp.CreateDirectory("Library");
        var selection = new ItchPackageSelection(42, Guid.NewGuid(),
            new ItchUpload(201, null, "game.zip", 100, null, true, false, ItchUploadStatus.Ready), "linux");
        var parent = defaultTarget ? null : temp.CreateDirectory("external");
        var plan = ItchDownloadPlan.Create(temp.RootPath, selection, null,
            parent == null ? null : Path.Combine(parent, "Game")) with { SharedStagingOnly = !legacy, SelectedOffer = null };
        return new(Guid.NewGuid(), "historical-game", DownloadStore.Itch, DownloadKind.Installation, new string('A', 64),
            false, false, false, DownloadState.Completed, Platform: "linux", StoreGameId: "101", Itch: plan);
    }

    internal static void SavePending(TemporaryDirectory temp, params DownloadJob[] pending)
    {
        using var store = new DownloadQueueStore(temp.GetPath("State", "downloads.json"));
        store.Load();
        store.Save([], pendingItchCleanup: pending);
    }

    internal static int Pending(TemporaryDirectory temp)
    {
        using var state = JsonDocument.Parse(File.ReadAllBytes(temp.GetPath("State", "downloads.json")));
        return state.RootElement.GetProperty("PendingItchCleanup").GetArrayLength();
    }

    internal static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition())
            await Task.Delay(2, timeout.Token);
    }
}
