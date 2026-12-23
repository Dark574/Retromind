using System.Net;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed partial class ItchArchiveStoreTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("changed-resource")]
    [InlineData("changed-length")]
    [InlineData("identical")]
    public async Task F28F_ClassicSourceReuseRequiresTheCurrentHttpIdentity(string scenario)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var work = Work(root, "classic");
        CreateZip(work.Path, "original bytes");
        using var input = ItchPackageFile.Open(work, "package");
        var digest = await input.HashAsync(null, null, default);
        var plan = Plan(target);
        var offer = plan.Archive!.Offer with { UpdatedAt = F24Date, CatalogLength = digest.Length };
        plan = plan with { Archive = plan.Archive with { Offer = offer } };
        var original = new ItchPackageTransfer.PartialIdentity(new string('A', 64), new string('B', 64), digest.Length);
        await store.PublishAsync(Order(plan), input, digest with { ArchiveEvidence = new(offer, scenario == "missing" ? null : original) }, settings, default);
        var offered = scenario switch
        {
            "changed-resource" => original with { Resource = new string('C', 64) },
            "changed-length" or "missing" => original with { Length = digest.Length + 100 },
            _ => original
        };
        plan = plan with { Archive = plan.Archive with { Validator = offered } };
        Assert.Equal(scenario == "identical" ? 1 : 0, store.FindSourceCandidates(settings, "2", "linux", plan, default).Length);
    }

    [Theory]
    [InlineData(90, 10, 5, 6, 1, false)]
    [InlineData(10, 90, 5, 4, 0, false)]
    [InlineData(90, 10, 5, 6, 0, true)]
    public async Task F25_ExecutableOrdersRequireAConfirmedNewerOffer(long previous, long latest,
        long oldNumber, long newNumber, int expected, bool fail)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "previous", previous, oldNumber);
        var calls = 0;
        var permission = 0;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException("Unexpected payload.")));
        var provider = F24Provider(root, http, (_, _) =>
        {
            calls++;
            if (calls > 1 && fail) throw new ItchException(ItchFailure.Forbidden);
            return Task.FromResult(F24Uploads(F24Wharf(17, latest, newNumber)));
        }, record: method => { if (method == ItchRpcMethod.Ownership) permission++; });
        var checks = new List<ItchArchiveCheck>();
        long account = 0;
        Guid session = default;
        await store.CheckUpdatesAsync(settings, provider, null, batch => checks.AddRange(batch.Checks), default,
            (id, current) => (account, session) = (id, current), prepareDownload: true);
        if (fail)
        {
            checks.Clear();
            await store.CheckUpdatesAsync(settings, provider, "2", batch => checks.AddRange(batch.Checks), default);
            Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, Assert.Single(F24Statuses(store, settings, provider)).Value.Status);
        }
        var plans = store.UpdatePlans(settings, target, provider.ArchiveAccountContext!, account, session, "2", checks, default);
        Assert.Equal(expected, plans.Length);
        Assert.Equal(fail ? 2 : 1, calls);
        Assert.Equal(newNumber > oldNumber ? 1 : 0, permission);
        if (expected != 0)
        {
            var plan = Assert.Single(plans);
            Assert.True(plan.IsValid);
            Assert.Equal(latest, plan.BuildId);
            Assert.True(plan.Archive!.Only);
            Assert.True(store.CheckOrder(settings, plan.Archive, default).CanDownload);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F25_LateOffersAndCompletedPublicationDoNotCreateAnotherOrder(bool sameBytes)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var first = await F24Publish(root, store, settings, target, "first", "previous", 90, 5);
        var bytes = File.ReadAllBytes(Path.Combine(first.Directory.Path, Path.GetFileName(first.Receipt.PackagePath)));
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, (_, _) => Task.FromResult(F24Uploads(F24Wharf(17, 10, 6))));
        var checks = new List<ItchArchiveCheck>();
        long account = 0;
        Guid session = default;
        await store.CheckUpdatesAsync(settings, provider, "2", batch => checks.AddRange(batch.Checks), default,
            (id, current) => (account, session) = (id, current), prepareDownload: true);
        var plan = Assert.Single(store.UpdatePlans(settings, target, provider.ArchiveAccountContext!, account, session, "2", checks, default));
        var publication = await F24Publish(root, store, settings, target, "next", "new", 10, 6, sameBytes ? bytes : null);
        Assert.Equal(sameBytes, first.Receipt.Generation == publication.Receipt.Generation);
        Assert.Equal(ItchArchiveUpdateStatus.Current, store.CheckOrder(settings, plan.Archive!, default).Status);
        Assert.Empty(store.UpdatePlans(settings, target, provider.ArchiveAccountContext!, account, session, "2", checks, default));
    }

    [Fact]
    public async Task F25_ChangedProviderOfferFailsBeforeOpeningPackageBody()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "previous", 90, 5);
        var current = 10L;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException("Unexpected HTTP.")));
        var provider = F24Provider(root, http, (_, _) => Task.FromResult(F24Uploads(F24Wharf(17, current, 6))));
        var checks = new List<ItchArchiveCheck>();
        long account = 0;
        Guid session = default;
        await store.CheckUpdatesAsync(settings, provider, "2", batch => checks.AddRange(batch.Checks), default,
            (id, value) => (account, session) = (id, value), prepareDownload: true);
        var plan = Assert.Single(store.UpdatePlans(settings, target, provider.ArchiveAccountContext!, account, session, "2", checks, default));
        current = 11;
        var failure = await Assert.ThrowsAsync<ItchException>(() => provider.DownloadPackageAsync(2, plan, "linux",
            Work(root, "download"), 0, _ => { }, _ => { }, default));
        Assert.Equal(ItchFailure.ArchiveChanged, failure.Failure);
    }

    [Theory]
    [InlineData(90L, 10L, 5L, 6L, true)]
    [InlineData(10L, 90L, 6L, 5L, false)]
    [InlineData(10, 90, null, null, false)]
    public void F25_InstalledAndArchivedWharfUseSameComparison(long previous, long current, long? oldNumber,
        long? number, bool newer)
    {
        var old = F24Entry(previous, oldNumber);
        var next = F24Entry(current, number);
        var installed = new ItchInstallReceipt(Guid.NewGuid(), "installed", "2", 17, previous, "linux",
            new string('B', 64), new("game", "", []), InstalledUpload: ItchInstalledUpload.FromArchive(old.Receipt.Evidence));
        var offered = new ItchArchiveOnlineOffer(current, next.Receipt.Evidence.Offer, null);
        Assert.Equal(newer, ItchUpdateResult.CompareBuild(installed, offered).State == ItchUpdateState.Available);
        Assert.Equal(newer, ItchUpdateResult.IsArchivedUpdate(installed, next));
        var sameBytes = installed with { Sha256 = next.Receipt.Sha256 };
        Assert.False(ItchUpdateResult.IsArchivedUpdate(sameBytes, next));
        if (newer)
            Assert.Equal(ItchUpdateState.Current, DesktopDownloadWorkflow.EffectiveItchUpdate(sameBytes,
                [next], ItchUpdateResult.CompareBuild(installed, offered)).State);
        Assert.False(ItchUpdateResult.IsArchivedUpdate(installed, next with { Available = false }));
        Assert.False(ItchUpdateResult.IsArchivedUpdate(installed, next with { Receipt = next.Receipt with { UploadId = 18 } }));
    }

    [Theory]
    [InlineData(3L, 3L, 2L, false, (int)ItchUpdateState.ArchivedAvailable)]
    [InlineData(3L, 2L, 1L, true, (int)ItchUpdateState.ArchivedAvailable)]
    [InlineData(3L, 3L, 3L, false, (int)ItchUpdateState.Current)]
    [InlineData(3L, 2L, 3L, true, (int)ItchUpdateState.Current)]
    [InlineData(null, 2L, 1L, false, (int)ItchUpdateState.ArchivedAvailable)]
    public void F25_ProviderArchiveAndInstallationAreIndependent(long? provider, long archived, long installed,
        bool download, int state)
    {
        ItchArchiveStore.Entry Release(long version)
        {
            var entry = F24Entry(100-version, version);
            return entry with { Receipt = entry.Receipt with { Sha256 = new string((char)('A'+version), 64) } };
        }
        var entry = Release(archived);
        var previous = Release(installed);
        var receipt = new ItchInstallReceipt(Guid.NewGuid(), "installed", "2", 17, previous.Receipt.BuildId, "linux",
            previous.Receipt.Sha256, new("game", "", []), InstalledUpload: ItchInstalledUpload.FromArchive(previous.Receipt.Evidence));
        ItchUpdateResult online = new(ItchUpdateState.Offline);
        if (provider is { } latest)
        {
            var source = Release(latest);
            var offer = new ItchArchiveOnlineOffer(source.Receipt.BuildId, source.Receipt.Evidence.Offer, null);
            Assert.Equal(download, ItchArchiveUpdate.Compare(entry, offer).CanDownload);
            online = ItchUpdateResult.CompareBuild(receipt, offer);
        }
        Assert.Equal((ItchUpdateState)state, DesktopDownloadWorkflow.EffectiveItchUpdate(receipt, [entry], online).State);
        if (archived > installed)
            Assert.NotEqual(ItchUpdateState.ArchivedAvailable,
                DesktopDownloadWorkflow.EffectiveItchUpdate(receipt, [entry with { Available = false }], online).State);
        if (provider is { } offeredRelease && offeredRelease > archived && archived > installed)
        {
            var newestArchived = Release(offeredRelease);
            Assert.Equal(newestArchived.Receipt.BuildId,
                DesktopDownloadWorkflow.EffectiveItchUpdate(receipt, [entry, newestArchived], online).AvailableBuild);
        }
    }

    [Fact]
    public void F25_RollbackAndClassicChangeHaveDifferentArchiveAndInstallationDecisions()
    {
        var old = F24Entry(90, 5);
        old = old with { Receipt = old.Receipt with { Evidence = old.Receipt.Evidence with
            { Offer = old.Receipt.Evidence.Offer with { DeveloperVersion = "2.0" } } } };
        var next = new ItchArchiveOnlineOffer(10, old.Receipt.Evidence.Offer with
        { BuildNumber = 6, DeveloperVersion = "1.2" }, null);
        Assert.False(ItchArchiveUpdate.Compare(old, next).CanDownload);
        var classic = F24Entry();
        var offer = new ItchArchiveOnlineOffer(null, classic.Receipt.Evidence.Offer with { CatalogLength = 200 }, null);
        Assert.True(ItchArchiveUpdate.Compare(classic, offer).CanDownload);
        var installed = new ItchInstallReceipt(Guid.NewGuid(), "installed", "2", 17, null, "linux",
            new string('B', 64), new("game", "", []), InstalledUpload: ItchInstalledUpload.FromArchive(classic.Receipt.Evidence));
        Assert.False(ItchUpdateResult.IsArchivedUpdate(installed, classic));
        Assert.False(ItchUpdateResult.IsArchivedUpdate(installed, old));
    }
}
