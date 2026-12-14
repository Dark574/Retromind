using Retromind.Helpers;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchStagingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyPartialMigratesWithItsValidatorAndOnlyCanonicalRecords(bool extraMetadata)
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, legacy: true);
        var install = new ItchInstallation(temp.RootPath, job);
        var target = install.Target();
        var legacy = CreateLegacy(target, job);
        var packagePath = Path.Combine(legacy.Path, "package");
        await File.WriteAllBytesAsync(packagePath, [1, 2, 3]);
        var original = LinuxFileSystemHelper.ReadEntryIdentity(packagePath);
        var proof = new ItchPackageTransfer.PartialIdentity(new string('A', 64), new string('B', 64), 100);
        var record = Path.Combine(legacy.Path, "partial.json");
        if (extraMetadata)
            ItchPackageTransfer.WriteRecord(legacy, record, new { proof.Resource, proof.Validator, proof.Length, Url = "https://example.invalid/?token=test" });
        else
            ItchPackageTransfer.WriteRecord(legacy, record, proof);

        var work = await install.OpenWorkAsync(target, CancellationToken.None);
        Assert.Equal(temp.GetPath("State", "Downloads", "Itch", job.Id.ToString("N")), work.Path);
        Assert.False(Directory.Exists(legacy.Path));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(work.Path, "package")));
        Assert.Equal(proof, ItchPackageTransfer.ReadRecord<ItchPackageTransfer.PartialIdentity>(work, Path.Combine(work.Path, "partial.json")));
        Assert.DoesNotContain("https://", await File.ReadAllTextAsync(Path.Combine(work.Path, "partial.json")));
        if (!extraMetadata)
            Assert.Equal(original, LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(work.Path, "package")));
        Assert.Equal(work, await new ItchInstallation(temp.RootPath, job).OpenWorkAsync(target, CancellationToken.None));
    }

    [Fact]
    public async Task InterruptedPreparationDoesNotDiscardTheLegacyPackage()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, legacy: true);
        var install = new ItchInstallation(temp.RootPath, job);
        var target = install.Target();
        var legacy = CreateLegacy(target, job);
        File.WriteAllBytes(Path.Combine(legacy.Path, "package"), [1, 2, 3]);
        var interrupted = temp.CreateDirectory("State", "Downloads", "Itch", $".prepare-{job.Id:N}");
        File.WriteAllText(Path.Combine(interrupted, "owner.json"), "{");

        var work = await install.OpenWorkAsync(target, CancellationToken.None);
        Assert.False(Directory.Exists(interrupted));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(work.Path, "package")));
    }

    [Fact]
    public async Task InterruptedRecordPublicationAndCleanupCanBeRetried()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, legacy: false);
        var cancelled = new ItchInstallation(temp.RootPath, job with { State = DownloadState.Cancelled });
        var install = new ItchInstallation(temp.RootPath, job);
        var target = install.Target();
        var work = await install.OpenWorkAsync(target, CancellationToken.None);
        File.WriteAllText(Path.Combine(work.Path, $".retromind-{Guid.NewGuid():N}.tmp"), "{}");
        cancelled.ReleaseStaging();
        Assert.False(Directory.Exists(work.Path));

        Directory.CreateDirectory(work.Path);
        cancelled.ReleaseStaging();
        Assert.False(Directory.Exists(work.Path));
    }

    [Fact]
    public async Task ReleaseRequiresATerminalJobAndWorksWithoutTheInstallVolume()
    {
        using var temp = new TemporaryDirectory();
        var job = MakeJob(temp, legacy: false);
        var install = new ItchInstallation(temp.RootPath, job);
        var target = install.Target();
        var work = await install.OpenWorkAsync(target, CancellationToken.None);
        var package = Path.Combine(work.Path, "package");
        File.WriteAllBytes(package, [1, 2, 3]);
        Assert.Throws<InvalidOperationException>(install.ReleaseStaging);
        Assert.Throws<InvalidOperationException>(new ItchInstallation(temp.RootPath,
            job with { State = DownloadState.Completed, Revision = new string('A', 64), Reason = DownloadReason.SavePending }).ReleaseStaging);
        Assert.True(File.Exists(package));

        Directory.Move(target.Path, temp.GetPath("unplugged"));
        new ItchInstallation(temp.RootPath, job with { State = DownloadState.Cancelled }).ReleaseStaging();
        Assert.False(Directory.Exists(work.Path));
        Assert.False(Directory.Exists(target.Path));
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity CreateLegacy(StoreDirectoryDeletionHelper.DirectoryIdentity target, DownloadJob job)
    {
        var directory = StoreDirectoryDeletionHelper.PrepareDirectory(Path.Combine(target.Path, $".download-{job.Id:N}"));
        ItchPackageTransfer.WriteRecord(directory, Path.Combine(directory.Path, "owner.json"), new { Job = job.Id });
        return directory;
    }

    private static DownloadJob MakeJob(TemporaryDirectory temp, bool legacy)
    {
        var parent = temp.CreateDirectory("external");
        var upload = new ItchUpload(201, null, "game.zip", 100, null, true, false, ItchUploadStatus.Ready);
        var plan = ItchDownloadPlan.Create(temp.RootPath, new(42, Guid.NewGuid(), upload, "linux"), null,
            Path.Combine(parent, "Game")) with { SharedStagingOnly = !legacy };
        return new(Guid.NewGuid(), "game", DownloadStore.Itch, DownloadKind.Installation, "", false, false, false,
            DownloadState.Paused, Platform: "linux", StoreGameId: "101", Itch: plan);
    }
}
