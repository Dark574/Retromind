using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed partial class DownloadManagerTests
{
    [Fact]
    public async Task F25_TechnicalSourceAndArchiveTargetDeduplicateAcrossKeysAndRestart()
    {
        using var temp = new TemporaryDirectory();
        var (_, settings, target) = ItchArchiveStoreTests.Configure(temp);
        var plan = ItchArchiveStoreTests.Plan(target, 501);
        var path = temp.GetPath("State", "downloads.json");
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("Queue must be paused."));
        try
        {
            manager.ToggleQueuePause();
            Assert.True(manager.Enqueue("first", DownloadStore.Itch, DownloadKind.OfflineInstaller,
                platform: "linux", storeGameId: "2", itch: plan));
            Assert.False(manager.Enqueue("second", DownloadStore.Itch, DownloadKind.OfflineInstaller,
                platform: "linux", storeGameId: "2", itch: plan));
            Assert.Equal(0, manager.EnqueueItchArchives([("2", "linux", plan)]));
            Assert.Equal(1, manager.EnqueueItchArchives([("2", "windows", plan)]));
            Assert.Equal(1, manager.EnqueueItchArchives([("2", "linux", plan with { BuildId = 502 })]));
        }
        finally { await manager.StopAsync(); manager.Release(); }
        manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("Queue must remain paused."));
        try
        {
            Assert.True(manager.IsQueuePaused);
            Assert.Equal(3, manager.Snapshot().Length);
            Assert.Equal(0, manager.EnqueueItchArchives([("2", "linux", plan)]));
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public async Task F25_ClassicValidatorIdentifiesTheRepresentationAcrossMetadataChanges()
    {
        using var temp = new TemporaryDirectory();
        var (_, settings, target) = ItchArchiveStoreTests.Configure(temp);
        var original = ItchArchiveStoreTests.Plan(target);
        var first = new ItchPackageTransfer.PartialIdentity(new string('A', 64), new string('B', 64), 100);
        var manual = original with { Archive = original.Archive! with { Validator = first } };
        var variant = new ItchArchiveVariant("2", 2, original.UploadId, "linux", original.Archive!.Offer.Channel, ItchArchiveOrigin.Classic);
        var offer = original.Archive.Offer with { Filename = "renamed.zip" };
        var checkedOffer = new ItchArchiveOnlineOffer(null, offer, first);
        var check = new ItchArchiveCheck(variant, [new string('C', 64)], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            checkedOffer, ItchArchiveUpdateReason.Unchecked);
        var update = original with { Archive = original.Archive with { Offer = offer, Update = check } };
        var distinct = update with { Archive = update.Archive! with { Update = check with
            { Offer = checkedOffer with { Validator = first with { Validator = new string('D', 64) } } } } };
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), new RecordingErrorService(),
            TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("Queue must be paused."));
        try
        {
            manager.ToggleQueuePause();
            Assert.Equal(1, manager.EnqueueItchArchives([("2", "linux", manual)]));
            Assert.Equal(0, manager.EnqueueItchArchives([("2", "linux", update)]));
            Assert.Equal(1, manager.EnqueueItchArchives([("2", "linux", distinct)]));
            Assert.Equal(2, manager.Snapshot().Length);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public async Task F25_LargePinnedBasesRespectThePersistentQueueByteLimit()
    {
        using var temp = new TemporaryDirectory();
        var (_, settings, target) = ItchArchiveStoreTests.Configure(temp);
        var original = ItchArchiveStoreTests.Plan(target, 501);
        var basis = Enumerable.Repeat(new string('F', 64), 1000).ToArray();
        var offers = Enumerable.Range(1, 50).Select(index =>
        {
            var product = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var variant = new ItchArchiveVariant(product, index, 17, "linux", original.Archive!.Offer.Channel, ItchArchiveOrigin.Wharf);
            var check = new ItchArchiveCheck(variant, basis, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                new(501, original.Archive.Offer, null), ItchArchiveUpdateReason.Unchecked);
            return (product, "linux", original with { Archive = original.Archive with { Update = check } });
        }).ToArray();
        var path = temp.GetPath("State", "downloads.json");
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("Queue must be paused."));
        int count;
        try
        {
            manager.ToggleQueuePause();
            count = manager.EnqueueItchArchives(offers);
            Assert.InRange(count, 1, offers.Length - 1);
            Assert.Equal(count, manager.Snapshot().Length);
            Assert.InRange(new FileInfo(path).Length, 1, 2 * 1024 * 1024);
        }
        finally { await manager.StopAsync(); manager.Release(); }

        manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("Queue must remain paused."));
        try
        {
            Assert.True(manager.IsQueuePaused);
            Assert.Equal(count, manager.Snapshot().Length);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public async Task F25_DifferentClassicRevisionsRemainIndependent()
    {
        using var temp = new TemporaryDirectory();
        var (_, settings, target) = ItchArchiveStoreTests.Configure(temp);
        var plan = ItchArchiveStoreTests.Plan(target);
        var next = plan with { Archive = plan.Archive! with { Offer = plan.Archive.Offer with { CatalogLength = 100 } } };
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), new RecordingErrorService(),
            TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("Queue must be paused."));
        try
        {
            manager.ToggleQueuePause();
            Assert.Equal(2, manager.EnqueueItchArchives([("2", "linux", plan), ("2", "linux", next), ("2", "linux", next)]));
            Assert.Equal(2, manager.Snapshot().Length);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }
}
