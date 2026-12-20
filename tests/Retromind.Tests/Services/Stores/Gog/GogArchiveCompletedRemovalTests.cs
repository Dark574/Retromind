using System.Diagnostics;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static GogArchiveManifestStore CompactingStore(Fixture fixture, RemovalQueue queue,
        Action<GogArchiveManifestCheckpoint, string>? checkpoint = null, Func<ArchivePackageKey, ArchiveUse>? use = null) =>
        new(checkpoint, fixture.Checks, queue.Manager.IsGogArchiveSourceInUse, queue.Manager.ReserveRemoval,
            use ?? queue.Manager.GetArchiveUse);



    [Fact]
    public async Task CompletedRetirementKeepsCompactHistoryWhileReplacementReceiptIsInUse()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.0", "previous");
        var next = await fixture.Publish("11", "2.0", "replacement", [old]);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue, use: key => key.Package == next.GenerationId
            ? ArchiveUse.Staging : queue.Manager.GetArchiveUse(key));
        Assert.Equal(GogArchiveCleanupRun.Busy, await store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, next, old)], () => true));
        var overview = await store.LoadOverviewAsync(fixture.Settings);
        var historic = overview.Receipts.Single(r => r.GenerationId == old.GenerationId);
        Assert.True(historic.IsFullyRemoved);
        Assert.Null(historic.Cleanup);
        Assert.NotNull(historic.RemovalHistory);
        var successor = overview.Receipts.Single(r => r.GenerationId == next.GenerationId);
        Assert.Contains(GogArchivePredecessor.From(old), successor.Replaces);
        var bytes = File.ReadAllBytes(ReceiptPath(fixture, historic));
        Assert.Equal(GogArchiveCleanupRun.Busy, await store.RunCleanupAsync(fixture.Settings, [], () => true, old.GenerationId));
        Assert.Equal(bytes, File.ReadAllBytes(ReceiptPath(fixture, historic)));
        store = CompactingStore(fixture, queue);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings, [], () => true, old.GenerationId));
        Assert.Equal(next.GenerationId, Assert.Single((await store.LoadOverviewAsync(fixture.Settings)).Receipts).GenerationId);
    }



    [Fact]
    public async Task CompletedRetirementCompactsOnlyTheIndependentProductUnderTheArchiveLease()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.0", "previous");
        var next = await fixture.Publish("11", "2.0", "replacement", [old]);
        var other = await fixture.Publish("22", "1.0", "other");
        await fixture.Store.RunCleanupAsync(fixture.Settings, [Completion(fixture.Settings, next, old)], () => true);
        var oldBytes = File.ReadAllBytes(ReceiptPath(fixture, old));
        var damaged = ReceiptPath(fixture, other);
        File.WriteAllText(damaged, "{invalid receipt");
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue);
        using (var lease = File.Open(Path.Combine(fixture.Archive, GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.True(Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease));
            Assert.Equal(GogArchiveCleanupRun.Busy, await store.FinishCompletedRemovalsAsync(fixture.Settings, ["11"], () => true));
            Assert.Equal(oldBytes, File.ReadAllBytes(ReceiptPath(fixture, old)));
        }
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings, ["11"], () => true));
        Assert.False(File.Exists(ReceiptPath(fixture, old)));
        Assert.Equal("{invalid receipt", File.ReadAllText(damaged));
        Assert.True(File.Exists(fixture.PartPath(other)));
        Assert.True(File.Exists(fixture.PartPath(next)));
    }















    internal static async Task<int> RunCompletedRetirementProbeAsync(string root, DownloadSettings settings, string product, string boundary)
    {
        await using var queue = new RemovalQueue(root, settings);
        var store = new GogArchiveManifestStore((phase, name) =>
        {
            if (phase.ToString() == boundary && (phase is GogArchiveManifestCheckpoint.RemovalReceipt or
                GogArchiveManifestCheckpoint.RemovalFinished || name == GogArchiveManifest.FileName))
                Environment.Exit(73);
        }, reserveCleanup: queue.Manager.ReserveRemoval, archiveUse: queue.Manager.GetArchiveUse);
        return await store.FinishCompletedRemovalsAsync(settings, [product], () => true) == GogArchiveCleanupRun.Finished ? 0 : 1;
    }




}
