using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task F28G_CurrentBaseFamilyQueuesOnlySelectedMissingSetsAndSurvivesRestart()
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings with { KeepGogInstallers = true };
        var main = await fixture.Publish("11", "1.0", "base", installerFileName: "base.exe", binParts: 0);
        var present = await fixture.Publish("100", "1.0", "100", parent: "11", installerFileName: "dlc-100.exe", binParts: 0);
        var children = Enumerable.Range(100, 34).Select(id => id.ToString()).ToArray();
        using var api = new GogArchiveInventoryTests.Fixture(["11", .. children, "900", "901"], ["11"]);
        api.AddProduct("11", "Game 11", [.. children, "900", "901"], api.Group("windows", "en", "fixture-group", "1.0", api.Part("base.exe", "base")));
        foreach (var id in children)
            api.AddProduct(id, "DLC " + id, [], api.Group("windows", id == "133" ? "neutral" : "en", "fixture-group", "1.0",
                api.Part("dlc-" + id + ".exe", id)));
        api.AddProduct("900", "Linux only", [], api.Group("linux", "en", "other", "1.0", api.Part("linux.sh", "linux")));
        api.AddProduct("901", "Unverified DLC", [], api.Group("windows", "en", "other", "1.0", api.Part("unknown.exe", "unknown", checksum: false)));
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(settings);
        var comparison = await api.Inventory.CompareArchiveAsync(fixture.Store, settings, overview, "11", onlySelected: true, includeCurrentDownload: true);
        var plan = Assert.Single(comparison.Variants).Plan!;
        var snapshot = new GogArchiveOfferSnapshot(settings, overview, comparison);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, main).Concat(PartPaths(fixture, present)));
        var first = await GogArchiveDownloadPlanning.PrepareManualFamilyAsync(api.Inventory, fixture.Store, snapshot, plan, true, _ => false, default);
        Assert.NotNull(first);
        Assert.True(first.Main.Present);
        Assert.Equal(0, first.Main.DownloadBytes);
        Assert.Equal(34, first.Dlcs.Length);
        Assert.Equal(1, first.UnavailableDlc);
        Assert.True(first.Dlcs.Single(choice => choice.Download.Product.Id == "100").Present);
        Assert.Equal("neutral", first.Dlcs.Single(choice => choice.Download.Product.Id == "133").Download.Language);
        Assert.DoesNotContain(first.Dlcs, choice => choice.Download.Product.Id is "900" or "901");
        Guid[] queuedIds;
        await using (var queue = new RemovalQueue(fixture.Root.RootPath, settings))
        {
            queue.Manager.ToggleQueuePause();
            var library = first.Dlcs.Single(choice => choice.Download.Product.Id == "101").Download;
            Assert.True(queue.Manager.Enqueue("library-dlc", DownloadStore.Gog, DownloadKind.Update, revision: library.ProviderRevision,
                platform: "windows", storeGameId: "101"));
            var pending = first.Dlcs.Single(choice => choice.Download.Product.Id == "102").Download;
            Assert.Equal(1, queue.Manager.EnqueueArchives([pending], manualSelection: true));
            var family = await GogArchiveDownloadPlanning.PrepareManualFamilyAsync(api.Inventory, fixture.Store, snapshot, plan, true,
                queue.Manager.IsManualArchiveDownloadPending, default);
            Assert.NotNull(family);
            Assert.True(family.Main.Present);
            Assert.Equal(2, family.Dlcs.Count(choice => choice.Pending));
            var chosen = family.Dlcs.Where(choice => choice.NeedsQueue && choice.Download.Product.Id is "103" or "133").ToArray();
            Assert.Equal(2, chosen.Length);
            Assert.All(chosen, choice => Assert.Null(choice.Download.CleanupConsent));
            Assert.Equal(2, queue.Manager.EnqueueArchives(chosen.Select(choice => choice.Download), manualSelection: true));
            Assert.Equal(0, queue.Manager.EnqueueArchives(chosen.Select(choice => choice.Download), manualSelection: true));
            Assert.Equal(4, queue.Manager.Snapshot().Length);
            Assert.DoesNotContain(queue.Manager.Snapshot(), row => row.Job.StoreGameId is "11" or "100");
            queuedIds = queue.Manager.Snapshot().Select(row => row.Job.Id).ToArray();
        }
        await using (var restarted = new RemovalQueue(fixture.Root.RootPath, settings))
        {
            Assert.True(restarted.Manager.IsQueuePaused);
            Assert.Equal(queuedIds, restarted.Manager.Snapshot().Select(row => row.Job.Id));
            Assert.All(restarted.Manager.Snapshot().Where(row => row.Job.ArchiveDownload != null), row =>
            {
                Assert.False(row.Job.InstallRequested);
                Assert.Null(row.Job.ArchiveDownload!.CleanupConsent);
            });
        }
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
        await CheckFamilyQueueLimits(first.Dlcs.Where(choice => choice.NeedsQueue).Take(2).Select(choice => choice.Download).ToArray(), settings);
        File.AppendAllText(fixture.PartPath(main), "changed");
        Assert.Null(await GogArchiveDownloadPlanning.PrepareManualFamilyAsync(api.Inventory, fixture.Store, snapshot, plan, true, _ => false, default));
    }

    private static async Task CheckFamilyQueueLimits(GogArchiveDownload[] selected, DownloadSettings settings)
    {
        foreach (var sizeLimit in new[] { false, true })
        {
            using var root = new TemporaryDirectory();
            var path = root.GetPath("queue", "queue.json");
            DownloadJob CreateJob(int index, int generations = 0)
            {
                var id = (10000 + index).ToString();
                var plan = selected[0] with { Product = selected[0].Product with { Id = id },
                    Generations = [.. Enumerable.Range(1, generations).Select(number => number.ToString("X64"))] };
                return new(Guid.NewGuid(), "archive-" + id, DownloadStore.Gog, DownloadKind.OfflineInstaller,
                    plan.ProviderRevision, false, false, false, DownloadState.Queued, Platform: "windows", StoreGameId: id,
                    ArchiveTarget: plan.Target, ArchiveDownload: plan);
            }
            var existing = new List<DownloadJob>();
            if (sizeLimit)
            {
                var large = CreateJob(0, 128);
                var jobBytes = DownloadQueueStore.RemainingBytes(new(true, [])) - DownloadQueueStore.RemainingBytes(new(true, [large]));
                var count = (int)(DownloadQueueStore.RemainingBytes(new(true, [])) / (jobBytes + 1));
                existing.AddRange(Enumerable.Range(0, count).Select(index => CreateJob(index, 128)));
                var free = DownloadQueueStore.RemainingBytes(new(true, existing));
                var smallBytes = jobBytes - 128 * 67;
                if (free >= smallBytes + 1024)
                {
                    var parts = (int)Math.Min(128, (free - smallBytes - 512) / 67);
                    existing.Add(CreateJob(count, parts));
                }
                Assert.InRange(DownloadQueueStore.RemainingBytes(new(true, existing)), 0, 1700);
            }
            else existing.AddRange(Enumerable.Range(0, DownloadQueueStore.Capacity - 1).Select(index => CreateJob(index)));
            using (var store = new DownloadQueueStore(path))
            {
                store.Load();
                store.Save(existing, true);
            }
            var before = File.ReadAllBytes(path);
            await using (var queue = new RemovalQueue(root.RootPath, settings))
            {
                Assert.True(queue.Manager.IsQueuePaused);
                Assert.Equal(sizeLimit ? 0 : 1, queue.Manager.EnqueueArchives(selected, manualSelection: true));
                Assert.Equal(existing.Count + (sizeLimit ? 0 : 1), queue.Manager.Snapshot().Length);
            }
            if (sizeLimit) Assert.Equal(before, File.ReadAllBytes(path));
            using var reopened = new DownloadQueueStore(path);
            var saved = reopened.Load();
            Assert.All(existing, job => Assert.Contains(saved.Jobs, candidate => candidate.Id == job.Id));
            Assert.Equal(existing.Count + (sizeLimit ? 0 : 1), saved.Jobs.Count);
        }
    }

    [Fact]
    public async Task F28G_CompletedFamilyAndStaleAccountOrArchiveDoNotOfferASecondTransfer()
    {
        using var fixture = new Fixture();
        var main = await fixture.Publish("11", "1.0", "base", platform: GogInstallPlatform.Linux);
        await fixture.Publish("22", "1.0", "dlc", platform: GogInstallPlatform.Linux, parent: "11", installerFileName: "dlc.sh");
        using var api = new GogArchiveInventoryTests.Fixture(["11", "22"], ["11"]);
        api.AddProduct("11", "Game 11", ["22"], api.Group("linux", "en", "fixture-group", "1.0", api.Part("setup.sh", "base")));
        api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "fixture-group", "1.0", api.Part("dlc.sh", "dlc")));
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var comparison = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11", onlySelected: true, includeCurrentDownload: true);
        var snapshot = new GogArchiveOfferSnapshot(fixture.Settings, overview, comparison);
        var plan = Assert.Single(comparison.Variants).Plan!;
        var family = await GogArchiveDownloadPlanning.PrepareManualFamilyAsync(api.Inventory, fixture.Store, snapshot, plan, true, _ => false, default);
        Assert.NotNull(family);
        Assert.True(family.Main.Present);
        Assert.True(Assert.Single(family.Dlcs).Present);
        Assert.DoesNotContain(family.Dlcs, choice => choice.NeedsQueue);
        var directory = fixture.Root.CreateDirectory("Archive", "Other");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await fixture.Store.SaveAsync(fixture.Settings, overview.Manifest,
            new("33", "Other", Path.GetFileName(directory)))).Status);
        Assert.False(await GogArchiveDownloadPlanning.IsCurrentAsync(api.Inventory, fixture.Store, family.Snapshot, fixture.Settings, default));
        await api.SignInAsync("other-account");
        Assert.Null(await GogArchiveDownloadPlanning.PrepareManualFamilyAsync(api.Inventory, fixture.Store, snapshot, plan, true, _ => false, default));
        Assert.Equal("base", File.ReadAllText(fixture.PartPath(main)));
    }
}
