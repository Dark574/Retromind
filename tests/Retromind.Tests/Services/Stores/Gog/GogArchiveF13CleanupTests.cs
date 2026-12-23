using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("dno_1.0.223_r", "dno_1.0.225_r", true)]
    [InlineData("dno_1.0.225_r", "dno_1.0.223_r", false)]
    [InlineData("game_1.9_release", "game_1.10_release", true)]
    [InlineData("game_1.9_release", "game_1.9_release", false)]
    [InlineData("game_1.9_release", "game_1.10_beta", false)]
    [InlineData("game_1.9_release", "other_1.10_release", false)]
    [InlineData("game_1.9_build_2", "game_1.10_build_3", false)]
    [InlineData("game_1.9_release", "game_1.2147483648_release", false)]
    [InlineData("game_1.9_release", "game_1..10_release", false)]
    public async Task F28G_StableAffixesAllowOnlyUnambiguousVersionOrder(string previousVersion, string newVersion, bool ordered)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", previousVersion, "previous");
        var next = await fixture.Publish("11", newVersion, "replacement", [old]);
        Assert.Equal(ordered, next.Replacement?.Operation != null);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.Equal(!ordered, File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(next)));
    }

    [Theory]
    [InlineData("forward")]
    [InlineData("rollback")]
    [InlineData("unverified")]
    [InlineData("no-consent")]
    public async Task F28G_ProviderOfferAndPublicationRequireBothVersionOrderAndConsent(string scenario)
    {
        using var fixture = new Fixture(enableCleanup: scenario != "no-consent", recordChecks: true);
        var old = await fixture.Publish("11", "dno_1.0.225_r", "original", installerFileName: "setup-old.exe");
        var version = scenario == "rollback" ? "dno_1.0.223_r" : "dno_1.0.227_r";
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"], checkStore: fixture.Checks);
        api.AddProduct("11", "Game 11", [], api.Group("windows", "en", "fixture-group", version,
            api.Part("setup-new.exe", "replacement", checksum: scenario != "unverified"),
            api.Part("setup-new-1.bin", "part replacement")));
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var comparison = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11", onlySelected: true);
        var variant = Assert.Single(comparison.Variants);
        if (scenario == "unverified")
        {
            Assert.Null(variant.Plan);
            await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
            Assert.True(File.Exists(fixture.PartPath(old)));
            return;
        }
        Assert.Equal(GogArchivePredecessor.From(old), variant.Plan!.Predecessor);
        var prepared = Assert.Single(await GogArchiveDownloadPlanning.PrepareAsync(api.Inventory, fixture.Store,
            new(fixture.Settings, overview, comparison), [variant.Plan], default));
        var next = await fixture.Publish("11", version, "replacement", installerFileName: "setup-new.exe", orderOverride: prepared.Download);
        Assert.Equal(scenario == "forward", next.Replacement?.Operation != null);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.Equal(scenario != "forward", File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(next)));
    }

    [Fact]
    public async Task F28G_PreexistingOrderedPairDoesNotCreateRetroactiveCleanupAuthority()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "dno_1.0.223_r", "original");
        var current = await fixture.Publish("11", "dno_1.0.225_r", "replacement");
        // The earlier comparator published this pair without an edge.
        EditReceipt(fixture, current, json => json.AsObject().Remove("replacement"));
        var review = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.Equal(GogArchiveCleanupReason.UnlinkedReplacement, Find(review, old).Reason);
        Assert.False(Find(review, old).IsCandidate);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(current)));
        Assert.Null((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts.Single(receipt => receipt.GenerationId == current.GenerationId).Replacement);
    }

    [Theory]
    [InlineData("5.44c+1.6ee", false)]
    [InlineData("5.45c+1.6ee", true)]
    public async Task F13_RealRtcwFamilyRequiresOrderedReplacementWithoutInstallation(string newVersion, bool ordered)
    {
        using var f = new Fixture();
        var ids = new[] { "1598952307", "1170735221", "1611847231" };
        foreach (var id in ids)
        {
            var parent = id == ids[0] ? null : ids[0];
            var previous = await f.Publish(id, "5.44c+december_ee_updates", "previous " + id,
                parent: parent, group: "installer_windows_en", installerFileName: id + "-95898.exe", legacyLayout: true);
            RemoveRecordedModes(f, previous, 6);
            var replacement = await f.Publish(id, newVersion, "replacement " + id, [previous],
                parent: parent, group: "installer_windows_en", installerFileName: id + "-96164.exe");
            var store = new GogArchiveManifestStore();
            var preview = await store.PreviewReviewedCleanupAsync(f.Settings, default);
            var row = Find(preview, previous);
            Assert.Equal(ordered ? GogArchiveCleanupReason.None : GogArchiveCleanupReason.UnclearVersionOrder, row.Reason);
            Assert.Equal(ordered ? GogArchivePredecessor.From(previous) : null, replacement.Replacement?.Previous);
            using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, previous).Concat(PartPaths(f, replacement)));
            await store.RunCleanupAsync(f.Settings, [], () => true);
            Assert.All(PartPaths(f, previous), path => Assert.Equal(!ordered, File.Exists(path)));
            Assert.All(PartPaths(f, replacement), path => Assert.True(File.Exists(path)));
            if (!ordered)
            {
                Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
                using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
                using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings,
                    () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
                await vm.LoadAssignments.ExecuteAsync(null);
                var model = vm.OverviewProducts.SelectMany(product => product.InstallerSets)
                    .FirstOrDefault(generation => generation.Receipt?.GenerationId == previous.GenerationId);
                Assert.NotNull(model);
                Assert.True(model.HasCleanupDetails);
            }
            else
            {
                var counts = opens.CountOpens();
                Assert.All(PartPaths(f, previous), path => Assert.Equal(1, counts[path]));
            }
        }
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        var result = await f.Store.LoadOverviewAsync(f.Settings);
        Assert.Empty(result.Issues);
        Assert.Equal(ordered ? 3 : 6, result.Receipts.Count(r => !r.IsFullyRemoved));
    }

    [Theory]
    [InlineData("1.2.3", "1.2.4", true)]
    [InlineData("1.5.2i-p3", "1.5.2j-p4", true)]
    [InlineData("2.7.0x GOG v1", "2.7.0x GOG v2", true)]
    [InlineData("2.7.0x GOG v2", "2.7.0x GOG v1", false)]
    [InlineData("2.7.0x GOG v2", "2.7.0x GOG v2", false)]
    [InlineData("5.45c+1.6ee", "5.44c+december_ee_updates", false)]
    [InlineData("2.0+buildA", "2.0+buildB", false)]
    [InlineData("1.0", "opaque", false)]
    public async Task F13_VersionOrderingDoesNotInferOrderFromChangedContent(string older, string offered, bool relation)
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", older, "previous");
        var replacement = await f.Publish("11", offered, "replacement", [previous]);
        Assert.Equal(relation, replacement.Replacement?.Operation != null);
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.Equal(!relation, File.Exists(f.PartPath(previous)));
        Assert.True(File.Exists(f.PartPath(replacement)));
    }

    [Fact]
    public async Task F13_PinnedPredecessorMustRetainItsExactRevision()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "previous");
        var destination = await f.Destination("11");
        var predecessor = GogArchivePredecessor.From(old);
        var order = new GogArchiveDownload(GogArchiveTarget.Capture(f.Settings), new string('A', 64),
            destination.Product, destination.BaseProduct, destination.RelativePath, old.Platform, old.Language!, old.GroupId!,
            new string('B', 64), [old.GenerationId], GogArchiveDownloadReason.UpdateVariant,
            f.Settings.GogCleanupConsent, Predecessor: predecessor);
        Assert.True(order.IsValid);
        f.Store.ValidateOrder(destination, order, default);
        var conflicting = order with { Predecessor = predecessor with { PackageRevision = new string('C', 64) } };
        Assert.True(conflicting.IsValid);
        Assert.Throws<GogArchiveOfferChanged>(() => f.Store.ValidateOrder(destination, conflicting, default));
        Assert.False((order with { Predecessor = predecessor with { GenerationId = new string('D', 64) } }).IsValid);
        Assert.True(File.Exists(f.PartPath(old)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F13_ImportedHistoricalModeUsesExistingConsentAndContentCheck(bool approved)
    {
        using var root = new Fixture();
        var settings = root.Settings with { GogImportedCleanupConsent = approved ? Guid.NewGuid() : null };
        using var f = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var previous = await f.AdoptInPlace(version: "2.7.0x GOG v1", explicitBinding: true);
        RemoveRecordedModes(f, previous, 6);
        var next = await f.Publish("11", "2.7.0x GOG v2", "replacement", [previous],
            platform: GogInstallPlatform.Linux, installerFileName: "replacement.sh");
        var row = Find(await f.Store.PreviewReviewedCleanupAsync(settings, default), previous);
        Assert.Equal(approved ? GogArchiveCleanupReason.None : GogArchiveCleanupReason.ImportCleanupDisabled, row.Reason);
        using var opens = new GogArchiveManifestTests.OpenMonitor([f.PartPath(previous)]);
        await f.Store.RunCleanupAsync(settings, [], () => true);
        Assert.Equal(!approved, File.Exists(f.PartPath(previous)));
        Assert.True(File.Exists(f.PartPath(next)));
        Assert.Equal(approved ? 1 : 0, opens.CountOpens()[f.PartPath(previous)]);
    }
}
