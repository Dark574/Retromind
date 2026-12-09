using System.Diagnostics;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveManifestTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveManifestProcessTests
{
    [Theory]
    [InlineData("BeforeFileSync", false)]
    [InlineData("BeforeRename", false)]
    [InlineData("AfterRename", true)]
    [InlineData("Synced", true)]
    public async Task AbruptProcessExitAtPublicationBoundaryKeepsAWholeManifest(string point, bool published)
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore();
        await Save(store, settings, await store.LoadAsync(settings), new("123", "Old", "Game"));

        using var probe = StartProbe(root, settings, point);
        try
        {
            await WaitForCheckpointAsync(probe);
            probe.Kill();
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await StopProbeAsync(probe); }

        var after = await new GogArchiveManifestStore().LoadAsync(settings);
        Assert.Equal(GogArchiveManifestStatus.Ready, after.Status);
        Assert.Equal(published ? "New" : "Old", Assert.Single(after.Assignments).ProductTitle);
        Assert.Contains("Old", File.ReadAllText(Backup(root)));
        var next = await Save(store, settings, after, new("123", "Resumed", "Game"));
        Assert.Equal("Resumed", Assert.Single(next.Assignments).ProductTitle);
    }

    [Fact]
    public async Task IndependentProcessLeaseAndStaleSnapshotsPreventLostUpdates()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        root.CreateDirectory("archive", "Other");
        var settings = Confirm(root);
        var store = new GogArchiveManifestStore();
        var original = await Save(store, settings, await store.LoadAsync(settings), new("123", "Old", "Game"));

        using var probe = StartProbe(root, settings, "BeforeRename");
        try
        {
            await WaitForCheckpointAsync(probe);
            var during = await store.LoadAsync(settings);
            Assert.Equal("Old", Assert.Single(during.Assignments).ProductTitle);
            var racing = await store.SaveAsync(settings, original, new("456", "Other", "Other"));
            Assert.Equal(GogArchiveManifestWriteStatus.Busy, racing.Status);

            await probe.StandardInput.WriteLineAsync("publish");
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, probe.ExitCode);
        }
        finally { await StopProbeAsync(probe); }

        var stale = await store.SaveAsync(settings, original, new("456", "Other", "Other"));
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, stale.Status);
        var latest = Assert.IsType<GogArchiveManifestSnapshot>(stale.Snapshot);
        Assert.Equal("New", Assert.Single(latest.Assignments).ProductTitle);
        var both = await Save(store, settings, latest, new("456", "Other", "Other"));
        Assert.Equal(["123", "456"], both.Assignments.Select(entry => entry.ProductId));
        Assert.Equal("New", both.Assignments[0].ProductTitle);
    }

    [Theory]
    [InlineData("BeforeRename", false)]
    [InlineData("AfterRename", true)]
    [InlineData("Synced", true)]
    public async Task PackagePublicationSurvivesProcessExitAtAtomicBoundary(string point, bool published)
    {
        using var root = new TemporaryDirectory();
        using var api = GogArchiveAdoptionTests.SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("123", null, "Game"));

        using var probe = StartProbe(root, setup.Settings, point, package: true);
        try
        {
            await WaitForCheckpointAsync(probe);
            probe.Kill();
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await StopProbeAsync(probe); }

        var after = await setup.Store.ReadPackagesAsync(setup.Settings, setup.Snapshot);
        Assert.Equal(published ? 1 : 0, after.Receipts.Count);
        Assert.Empty(after.Issues);
        Assert.Equal(setup.Snapshot.Assignments.ToArray(), (await setup.Store.LoadAsync(setup.Settings)).Assignments.ToArray());
        var next = await GogArchiveAdoptionTests.Adopt(api, setup);
        Assert.Equal(published ? GogArchiveAdoptionStatus.AlreadyRecorded : GogArchiveAdoptionStatus.Saved,
            Assert.Single(next.Items).Status);
        Assert.Equal("game", File.ReadAllText(root.GetPath("archive", "Game", "setup.sh")));
    }

    [Fact]
    public async Task SeparatePackageWritersShareTheManifestLease()
    {
        using var root = new TemporaryDirectory();
        using var api = GogArchiveAdoptionTests.SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("123", null, "Game"));
        using var probe = StartProbe(root, setup.Settings, "BeforeRename", package: true);
        try
        {
            await WaitForCheckpointAsync(probe);
            Assert.Equal(GogArchiveAdoptionStatus.Busy, Assert.Single((await GogArchiveAdoptionTests.Adopt(api, setup)).Items).Status);
            Assert.Equal(GogArchiveManifestWriteStatus.Busy,
                (await setup.Store.RemoveAsync(setup.Settings, setup.Snapshot, "123")).Status);
            await probe.StandardInput.WriteLineAsync("publish");
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, probe.ExitCode);
        }
        finally { await StopProbeAsync(probe); }
        Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));
        Assert.Equal(GogArchiveAdoptionStatus.AlreadyRecorded,
            Assert.Single((await GogArchiveAdoptionTests.Adopt(api, setup)).Items).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIndependentManifestOrPackageWriterBlocksOnlyTheArchivePartOfAMetadataBackup(bool package)
    {
        using var root = new TemporaryDirectory();
        using var api = GogArchiveAdoptionTests.SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("123", "Old", "Game"));
        var service = new MetadataBackupService(root.RootPath);
        using var probe = StartProbe(root, setup.Settings, "BeforeRename", package);
        try
        {
            await WaitForCheckpointAsync(probe);
            var during = await service.CreateBackupAsync(GogArchiveBackupTests.Content(setup.Settings), MetadataBackupReason.Manual);
            Assert.Equal(MetadataArchiveBackupStatus.Failed, during.Archive.Status);
            Assert.True(during.IsValid);
            await probe.StandardInput.WriteLineAsync("publish");
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, probe.ExitCode);
        }
        finally { await StopProbeAsync(probe); }
        var after = await service.CreateBackupAsync(GogArchiveBackupTests.Content(setup.Settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, after.Archive.Status);
        Assert.Equal(package ? 1 : 0, after.Archive.PackageReceipts);
    }

    internal static async Task<int> RunProbeAsync(string[] args)
    {
        if (args.Length != 4 || !Enum.TryParse<GogArchiveManifestCheckpoint>(args[3], out var point))
            return 2;
        var archive = Path.GetFullPath(args[1]);
        var profile = Path.GetDirectoryName(archive);
        if (profile == null || Path.GetFileName(archive) != "archive" ||
            Path.GetDirectoryName(profile) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(profile).StartsWith("retromind-tests-", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(profile, "manifest-process-fixture")))
            return 2;

        var settings = new DownloadSettings { GogArchiveDirectory = archive, GogArchiveIdentity = args[2] };
        var package = args[0] == "--gog-archive-package-probe";
        var store = new GogArchiveManifestStore((checkpoint, name) =>
        {
            if (checkpoint != point || (package ? !name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal) :
                name != GogArchiveManifest.FileName))
                return;
            Console.WriteLine("checkpoint");
            if (Console.ReadLine() != "publish")
                throw new IOException("Archive probe publication stopped.");
        });
        var snapshot = await store.LoadAsync(settings);
        if (package)
        {
            using var api = GogArchiveAdoptionTests.SingleProduct("game");
            await api.SignInAsync();
            var result = await api.Inventory.AdoptAsync(store, settings, snapshot, null);
            return result.Items.Any(item => item.Status == GogArchiveAdoptionStatus.Saved) ? 0 : 1;
        }
        var write = await store.SaveAsync(settings, snapshot, new("123", "New", "Game"));
        return write.Status == GogArchiveManifestWriteStatus.Saved ? 0 : 1;
    }

    private static Process StartProbe(TemporaryDirectory root, DownloadSettings settings, string point, bool package = false)
    {
        root.CreateFile("manifest-process-fixture", string.Empty);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, WorkingDirectory = root.RootPath
        };
        start.ArgumentList.Add(typeof(GogArchiveManifestProcessTests).Assembly.Location);
        start.ArgumentList.Add(package ? "--gog-archive-package-probe" : "--gog-archive-manifest-probe");
        start.ArgumentList.Add(settings.GogArchiveDirectory!);
        start.ArgumentList.Add(settings.GogArchiveIdentity!);
        start.ArgumentList.Add(point);
        return Process.Start(start)!;
    }

    private static async Task WaitForCheckpointAsync(Process probe)
    {
        var line = await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(line == "checkpoint", line ?? await probe.StandardError.ReadToEndAsync());
    }

    private static async Task StopProbeAsync(Process probe)
    {
        if (!probe.HasExited)
            probe.Kill();
        await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
