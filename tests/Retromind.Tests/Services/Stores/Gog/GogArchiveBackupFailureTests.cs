using System.Diagnostics;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveBackupTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveBackupFailureTests
{
    [Theory]
    [InlineData("file-sync")]
    [InlineData("directory-sync")]
    [InlineData("replaced")]
    public async Task VisibleRestoredReceiptCanBeConfirmedWithoutBeingRewritten(string obstacle)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var stored = fixture.Files.First(file => Path.GetFileName(file.Path).StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal));
        var path = PathInArchive(root, stored.Path);
        File.Delete(path);
        var restore = await Review(fixture, backup);
        var failedPublisher = new GogArchiveManifestStore(checkpoint: (step, name) =>
        {
            if (step == GogArchiveManifestCheckpoint.BeforeDirectorySync && name == Path.GetFileName(path))
                throw new IOException("Simulated receipt directory I/O failure.", 5);
        });
        var interrupted = await failedPublisher.RestoreBackupAsync(fixture.Settings, restore.Plan, [stored.Path], default);
        Assert.Equal(GogArchiveRestoreOutcome.Uncertain, Assert.Single(interrupted.Entries).Outcome);
        Assert.True(File.Exists(path));
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        var bytes = await File.ReadAllBytesAsync(path);
        var identity = LinuxFileSystemHelper.ReadEntryIdentity(path);

        var preview = await Review(fixture, backup);
        var row = Assert.Single(preview.Plan.Entries, entry => entry.Key == stored.Path);
        Assert.Equal(GogArchiveRestoreState.Identical, row.State);
        Assert.NotNull(row.ReceiptToConfirm);
        Assert.False(row.CanSelect); // “Select missing” must never include existing receipts.
        if (obstacle == "replaced")
        {
            var replacement = root.CreateFile("replacement", "");
            await File.WriteAllBytesAsync(replacement, bytes);
            File.Move(replacement, path, overwrite: true);
            identity = LinuxFileSystemHelper.ReadEntryIdentity(path);
        }
        var writes = 0;
        var faulty = new GogArchiveManifestStore(checkpoint: (step, name) =>
        {
            if (name != Path.GetFileName(path))
                return;
            if (step is GogArchiveManifestCheckpoint.BeforeRename or GogArchiveManifestCheckpoint.AfterRename)
                writes++;
            if (obstacle == "file-sync" && step == GogArchiveManifestCheckpoint.BeforeFileSync ||
                obstacle == "directory-sync" && step == GogArchiveManifestCheckpoint.BeforeDirectorySync)
                throw new IOException("Simulated re-confirmation I/O failure.", 5);
        });
        var failed = await faulty.RestoreBackupAsync(fixture.Settings, preview.Plan, [stored.Path], default);
        Assert.Equal(obstacle == "replaced" ? GogArchiveRestoreOutcome.Skipped : GogArchiveRestoreOutcome.Uncertain,
            Assert.Single(failed.Entries).Outcome);
        Assert.Equal(0, writes);

        var fresh = await Review(fixture, backup);
        var confirmed = await fixture.Service.RestoreArchiveMetadataAsync(fresh, fixture.Settings, [stored.Path]);
        Assert.Equal(GogArchiveRestoreStatus.Finished, confirmed.Status);
        Assert.Equal(GogArchiveRestoreOutcome.Confirmed, Assert.Single(confirmed.Entries).Outcome);
        Assert.Equal(identity, LinuxFileSystemHelper.ReadEntryIdentity(path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        if (obstacle != "replaced")
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(path));
    }

    [Theory]
    [InlineData("BeforeFileSync", false)]
    [InlineData("BeforeDirectorySync", true)]
    public async Task BackupIoFailureKeepsThePreviousCompleteZip(string failure, bool visible)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var prior = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.OnStartup);
        var fault = new MetadataBackupService(root.RootPath, checkpoint: (step, _) =>
        {
            if (step.ToString() == failure)
                throw new IOException("Simulated no space left on device during synchronization.", 28);
        });
        await Assert.ThrowsAsync<IOException>(() => fault.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.OnStartup));
        var backups = await fixture.Service.GetBackupsAsync();
        Assert.Equal(visible ? 2 : 1, backups.Count);
        Assert.All(backups, backup => Assert.True(backup.IsValid));
        Assert.True(File.Exists(prior.FilePath));
        Assert.Empty(Directory.GetFiles(fault.BackupDirectory, "*.tmp"));
    }

    [Theory]
    [InlineData("BeforeRename", false)]
    [InlineData("BeforeDirectorySync", true)]
    [InlineData("cancel", false)]
    public async Task RestoreFaultReportsWhichPackageWasPublishedAndCanResume(string failure, bool visible)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var packages = fixture.Files.Where(file => Path.GetFileName(file.Path).StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
            .ToArray();
        foreach (var package in packages)
            File.Delete(PathInArchive(root, package.Path));
        using var cancel = new CancellationTokenSource();
        var count = 0;
        var point = failure == "cancel" ? "BeforeRename" : failure;
        var store = new GogArchiveManifestStore((step, name) =>
        {
            if (step.ToString() != point || !name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal) || ++count != 2)
                return;
            if (failure == "cancel")
                cancel.Cancel();
            else
                throw new IOException("Injected archive restore fault.");
        });
        var service = new MetadataBackupService(root.RootPath, archiveStore: store);
        var reviewed = await Review(fixture, backup);
        var result = await service.RestoreArchiveMetadataAsync(reviewed, fixture.Settings, packages.Select(file => file.Path).ToArray(), cancel.Token);
        Assert.Equal(failure == "cancel" ? GogArchiveRestoreStatus.Cancelled : GogArchiveRestoreStatus.Failed, result.Status);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, result.Entries[0].Outcome);
        Assert.Equal(failure == "cancel" ? GogArchiveRestoreOutcome.Cancelled : visible ? GogArchiveRestoreOutcome.Uncertain :
            GogArchiveRestoreOutcome.Failed, result.Entries[1].Outcome);
        Assert.Equal(visible ? 3 : failure != "cancel" ? 2 : 1,
            result.Entries.Count(row => row.Outcome is GogArchiveRestoreOutcome.Restored or GogArchiveRestoreOutcome.Uncertain));
        var retry = await Review(fixture, backup);
        var missing = retry.Plan.Entries.Where(row => row.CanSelect).Select(row => row.Key).ToArray();
        if (missing.Length > 0)
            Assert.All((await fixture.Service.RestoreArchiveMetadataAsync(retry, fixture.Settings, missing)).Entries,
                row => Assert.Equal(GogArchiveRestoreOutcome.Restored, row.Outcome));
        Assert.All(packages, file => Assert.Equal(file.Bytes, File.ReadAllBytes(PathInArchive(root, file.Path))));
    }

    [Theory]
    [InlineData(false, "BeforePublish", false)]
    [InlineData(false, "BeforeDirectorySync", true)]
    [InlineData(true, "BeforeRename", false)]
    [InlineData(true, "AfterRename", true)]
    public async Task AbruptProcessExitLeavesOnlyWholePublishedMetadata(bool restore, string point, bool published)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var before = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var package = fixture.Files.First(file => Path.GetFileName(file.Path).StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal));
        if (restore)
            File.Delete(PathInArchive(root, package.Path));
        using var probe = StartProbe(root, fixture.Settings, point, restore, before.FilePath);
        try
        {
            var line = await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(line == "checkpoint", line ?? await probe.StandardError.ReadToEndAsync());
            probe.Kill();
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (!probe.HasExited)
                probe.Kill();
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.All(await fixture.Service.GetBackupsAsync(), item => Assert.True(item.IsValid));
        if (restore)
        {
            Assert.Equal(published, File.Exists(PathInArchive(root, package.Path)));
            var review = await Review(fixture, before);
            Assert.Equal(published ? GogArchiveRestoreState.Identical : GogArchiveRestoreState.Missing,
                review.Plan.Entries.Single(row => row.Key == package.Path).State);
            if (published)
            {
                var result = await fixture.Service.RestoreArchiveMetadataAsync(review, fixture.Settings, [package.Path]);
                Assert.Equal(GogArchiveRestoreOutcome.Confirmed, Assert.Single(result.Entries).Outcome);
            }
        }
        else
            Assert.Equal(published ? 2 : 1, (await fixture.Service.GetBackupsAsync()).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateMount_BackupAndRestoreRejectAReplacedArchive(bool restore)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        var target = root.CreateDirectory("archive");
        var original = root.CreateDirectory("original");
        var replacement = root.CreateDirectory("replacement");
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, target);
        var replaced = false;
        try
        {
            var fixture = MakeFixture(root);
            var fault = new GogArchiveManifestStore((step, name) =>
            {
                if (restore ? step != GogArchiveManifestCheckpoint.BeforeRename ||
                    !name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal) :
                    step != GogArchiveManifestCheckpoint.BackupCaptured)
                    return;
                GogArchiveManifestTests.MountCommand("mount", "--bind", replacement, target);
                replaced = true;
            });
            var service = new MetadataBackupService(root.RootPath, archiveStore: fault);
            if (restore)
            {
                var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
                var package = fixture.Files.First(file => Path.GetFileName(file.Path).StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal));
                File.Delete(PathInArchive(root, package.Path));
                var reviewed = await Review(fixture, backup);
                var result = await service.RestoreArchiveMetadataAsync(reviewed, fixture.Settings, [package.Path]);
                Assert.Equal(GogArchiveRestoreOutcome.Failed, Assert.Single(result.Entries).Outcome);
                Assert.False(File.Exists(Path.Combine(original, package.Path)));
            }
            else
            {
                var backup = await service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
                Assert.Equal(MetadataArchiveBackupStatus.VolumeDifferent, backup.Archive.Status);
            }
            Assert.True(replaced);
            Assert.Empty(Directory.GetFileSystemEntries(replacement));
        }
        finally
        {
            if (replaced)
                GogArchiveManifestTests.MountCommand("umount", target);
            GogArchiveManifestTests.MountCommand("umount", target);
        }
    }

    private static Process StartProbe(TemporaryDirectory root, DownloadSettings settings, string point, bool restore, string zip)
    {
        root.CreateFile("archive-backup-process-fixture", "");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, WorkingDirectory = root.RootPath
        };
        start.ArgumentList.Add(typeof(GogArchiveBackupFailureTests).Assembly.Location);
        start.ArgumentList.Add(restore ? "--gog-archive-metadata-restore-probe" : "--gog-archive-metadata-backup-probe");
        start.ArgumentList.Add(settings.GogArchiveDirectory!);
        start.ArgumentList.Add(settings.GogArchiveIdentity!);
        start.ArgumentList.Add(point);
        start.ArgumentList.Add(zip);
        return Process.Start(start)!;
    }

    internal static async Task<int> RunProbeAsync(string[] args)
    {
        if (args.Length != 5)
            return 2;
        var archive = Path.GetFullPath(args[1]);
        var profile = Path.GetDirectoryName(archive);
        if (profile == null || Path.GetFileName(archive) != "archive" ||
            Path.GetDirectoryName(profile) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(profile).StartsWith("retromind-tests-", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(profile, "archive-backup-process-fixture")))
            return 2;
        var settings = new DownloadSettings { GogArchiveDirectory = archive, GogArchiveIdentity = args[2] };
        var point = args[3];
        if (args[0] == "--gog-archive-metadata-backup-probe")
        {
            var service = new MetadataBackupService(profile, checkpoint: (step, _) => Pause(step.ToString()));
            await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        }
        else
        {
            var store = new GogArchiveManifestStore((step, name) =>
            {
                if (name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                    Pause(step.ToString());
            });
            var service = new MetadataBackupService(profile, archiveStore: store);
            var reviewed = await service.PreviewArchiveRestoreAsync(args[4], settings);
            if (reviewed == null)
                return 2;
            await service.RestoreArchiveMetadataAsync(reviewed, settings, reviewed.Plan.Entries.Where(row => row.CanSelect)
                .Select(row => row.Key).ToArray());
        }
        return 0;

        void Pause(string step)
        {
            if (step != point)
                return;
            Console.WriteLine("checkpoint");
            if (Console.ReadLine() != "publish")
                throw new IOException("Archive backup probe stopped.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateMount_MarkerRecoveryRechecksTheMediaAndAcceptsAnExtRemount(bool useTmpfs)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        var target = root.CreateDirectory("archive");
        var original = root.CreateDirectory("original");
        var replacement = root.CreateDirectory("replacement");
        const string markerName = GogArchiveVolume.MarkerName;
        var marker = Path.Combine(target, markerName);
        var mounted = false;
        if (useTmpfs)
            GogArchiveManifestTests.MountCommand("mount", "-t", "tmpfs", "-o", "size=4m", "tmpfs", original);
        try
        {
            Mount(original);
            var fixture = MakeFixture(root);
            PersistSettings(root, fixture.Settings);
            var volume = GogArchiveVolume.Validate(fixture.Settings);
            string? binding;
            using (var archiveDirectory = new LinuxFileSystemHelper.DirectoryHandle(target,
                LinuxFileSystemHelper.ReadEntryIdentity(target)!.Value))
                binding = archiveDirectory.ReadExtFileSystemBinding();
            var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
            var markerBytes = File.ReadAllBytes(marker);
            File.Copy(Path.Combine(target, GogArchiveManifest.FileName), Path.Combine(replacement, GogArchiveManifest.FileName));
            File.Delete(marker);
            var reviewed = await Review(fixture, backup);
            Assert.Equal(binding != null || reviewed.Plan.Backup.Volume?.MountId != null,
                reviewed.Plan.Entries.Any(row => row.CanSelect));

            Unmount();
            File.Copy(Path.Combine(original, GogArchiveManifest.FileName), Path.Combine(target, GogArchiveManifest.FileName));
            Assert.Empty((await Review(fixture, backup)).Plan.Entries);
            Mount(replacement);
            Assert.Empty((await Review(fixture, backup)).Plan.Entries);
            Assert.Equal(GogArchiveRestoreStatus.Stale, (await Restore(reviewed)).Status);
            Assert.False(File.Exists(marker));
            Unmount();

            Mount(original);
            var mountChanged = LinuxFileSystemHelper.ReadEntryIdentity(target)!.Value.MountId != volume.MountId;
            if (mountChanged)
                Assert.Equal(GogArchiveRestoreStatus.Stale, (await Restore(reviewed)).Status);
            var remounted = await Review(fixture, backup);
            if (binding == null)
                Assert.Empty(remounted.Plan.Entries);
            else
            {
                Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single((await Restore(remounted)).Entries).Outcome);
                Assert.Equal(markerBytes, File.ReadAllBytes(marker));
            }

            Task<GogArchiveRestoreResult> Restore(PreparedArchiveRestore plan) =>
                fixture.Service.RestoreArchiveMetadataAsync(plan, fixture.Settings, [GogArchiveManifestStore.RestoreVolumeMarkerKey]);
        }
        finally
        {
            if (mounted)
                Unmount();
            if (useTmpfs)
                GogArchiveManifestTests.MountCommand("umount", original);
        }

        void Mount(string source)
        {
            GogArchiveManifestTests.MountCommand("mount", "--bind", source, target);
            mounted = true;
        }

        void Unmount()
        {
            GogArchiveManifestTests.MountCommand("umount", target);
            mounted = false;
        }
    }
}
