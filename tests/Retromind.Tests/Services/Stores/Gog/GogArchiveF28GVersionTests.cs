using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("Windows 1.7.2.2442 Release", "Windows 1.7.2.2533 Release", 1)]
    [InlineData("dno_1.0.223_r", "dno_1.0.225_r", 1)]
    [InlineData("1.9", "1.10", 1)]
    [InlineData("1.05", "1.5", 0)]
    [InlineData("1.1.0.0", "1.1", 0)]
    [InlineData("1.9", "1.10.1", 1)]
    [InlineData("1.975.1", "1.98", null)]
    [InlineData("2.1.975.1", "2.1.98", null)]
    [InlineData("8.05.2018", "31.12.2017", null)]
    [InlineData("24.08.2016 (gog-4)", "24.08.2016 (gog-5)", 1)]
    [InlineData("24.08.2016 (gog-4)", "25.08.2016 (gog-5)", null)]
    [InlineData("2024.01.01.01", "2024.01.02.01", 1)]
    [InlineData("2.1.0", "2024.01.02.01", null)]
    [InlineData("1.21 (gog-7)", "1.21 (gog-8)", 1)]
    [InlineData("1.21 (gog-7)", "1.22", null)]
    [InlineData("1.21", "1.21 (gog-1)", null)]
    [InlineData("1.20 v3 GOG", "1.20 v4 gog", 1)]
    [InlineData("2.7.0x GOG v1", "2.7.0x GOG v2", 1)]
    [InlineData("0.51 gog v1", "0.51 GOG v2", 1)]
    [InlineData("0.51 gog v1 RC2", "0.51 gog v1 RC3", 1)]
    [InlineData("0.51 gog v1 RC2", "0.52.0", null)]
    [InlineData("0.51 gog v1 RC2", "0.51 gog v1", null)]
    [InlineData("0.51 gog v2 RC1", "0.51 gog v1 RC2", null)]
    [InlineData("1.0 RC1", "1.0 RC2", 1)]
    [InlineData("1.0 RC1", "1.1", null)]
    [InlineData("1.0 GOG v2", "1.1", null)]
    [InlineData("1.0-p2", "1.1 r3", null)]
    [InlineData("1.0a", "1.1", null)]
    [InlineData("1.5.2i-p3", "1.5.2j-p4", 1)]
    [InlineData("5.44c+december_ee_updates", "5.45c+1.6ee", 1)]
    [InlineData("1.0+beta", "1.1+release", null)]
    [InlineData("1.0a+beta", "1.1a+release", null)]
    [InlineData("1.0+buildA", "1.1+buildB", null)]
    [InlineData("1.0.0.2 hotfix", "1.0.0.3 hotfix", 1)]
    [InlineData("1.0 hotfix", "1.1", null)]
    [InlineData("alpha 1.0", "beta 1.1", null)]
    [InlineData("1.2 EE", "1.3 SE", null)]
    [InlineData("Windows 1.0 Release", "Linux 1.1 Release", null)]
    [InlineData("1.0 en", "1.1 de", null)]
    [InlineData("1.0.7.4_ddrawfix", "1.0.7.5_ddrawfix", 1)]
    [InlineData("1.0.7.4_ddrawfix", "1.0.7.5_compatfix", null)]
    [InlineData("55.1.1 2.1.41258 locfix", "55.2.1 2.1.41259 locfix", null)]
    [InlineData("1.3.2-29411 GOG v2", "1.3.3-29412 GOG v2", null)]
    [InlineData("1.7.5041 rev1065", "1.7.5041 rev1066", null)]
    [InlineData("patch#14", "patch#15", null)]
    [InlineData("vsub29b", "vsub30b", null)]
    [InlineData("(gog-2)", "(gog-3)", null)]
    [InlineData("1.32 GOG", "1.33 GOG", 1)]
    [InlineData("V1.0.21", "V1.0.22", 1)]
    [InlineData("v 1.0.11", "v 1.0.12", 1)]
    [InlineData("1.0.0.", "1.0.1.", null)]
    [InlineData("1.6.15.24357.8705766150", "1.6.15.24357.8705766151", null)]
    [InlineData("2510031634", "2510031634", null)]
    [InlineData("1.0 r9223372036854775808", "1.1 r9223372036854775809", null)]
    [InlineData("1.0.2147483648", "1.1.0", null)]
    [InlineData("1.0 RC9223372036854775808", "1.1 RC2", null)]
    [InlineData(null, null, null)]
    [InlineData("", "", null)]
    [InlineData(" ", " ", null)]
    [InlineData("n/a", "n/a", null)]
    public void F28G2_VersionOrderRequiresCompatibleSchemas(string? earlier, string? later, int? expected) =>
        AssertPublicationOrderAcrossCultures(earlier, later, expected);

    [Theory]
    [InlineData("1.9", "1.10", "1.11")]
    [InlineData("game_1.9_release", "game_1.10_release", "game_1.11_release")]
    [InlineData("Windows 1.7.2.2442 Release", "Windows 1.7.2.2533 Release", "Windows 1.7.3.1 Release")]
    [InlineData("0.51 gog v1 RC2", "0.51 gog v1 RC3", "0.51 gog v1 RC4")]
    [InlineData("1.21 (gog-7)", "1.21 (gog-8)", "1.21 (gog-9)")]
    [InlineData("2.7.0x GOG v1", "2.7.0x GOG v2", "2.7.0x GOG v3")]
    public void F28G2_OrderedSeriesIsConsistentAcrossCultures(string first, string second, string third)
    {
        AssertPublicationOrderAcrossCultures(first, second, 1);
        AssertPublicationOrderAcrossCultures(second, third, 1);
        AssertPublicationOrderAcrossCultures(first, third, 1);
        var oversized = new string('9', 4096);
        Assert.Null(GogArchivePublicationVersionComparer.Compare(oversized, oversized));
    }

    [Fact]
    public void F28G2_PublicationVersionLengthLimitAppliesToEitherArgument()
    {
        // Leading zeroes keep the numeric value in range on both sides of the limit.
        var atLimit = "1." + "9".PadLeft(510, '0');
        var overLimit = "1." + "9".PadLeft(511, '0');
        AssertPublicationOrderAcrossCultures(atLimit, "1.9", 0);
        AssertPublicationOrderAcrossCultures(atLimit, "1.10", 1);
        AssertPublicationOrderAcrossCultures(overLimit, "1.10", null);
        AssertPublicationOrderAcrossCultures(overLimit, overLimit, null);
    }

    [Fact]
    public void F28G2_PublicationVersionPreservesOrdinalLetterDifference() =>
        AssertPublicationOrderAcrossCultures("1.0a", "1.0z", 25);

    private static void AssertPublicationOrderAcrossCultures(string? earlier, string? later, int? expected)
    {
        var prior = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "de-DE", "en-US", "tr-TR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                Assert.Equal(expected, GogArchivePublicationVersionComparer.Compare(later, earlier));
                Assert.Equal(-expected, GogArchivePublicationVersionComparer.Compare(earlier, later));
                if (expected != null)
                {
                    Assert.Equal(0, GogArchivePublicationVersionComparer.Compare(earlier, earlier));
                    Assert.Equal(0, GogArchivePublicationVersionComparer.Compare(later, later));
                }
            }
        }
        finally { CultureInfo.CurrentCulture = prior; }
    }

    [Theory]
    [InlineData("1.98", "1.975.1")]
    [InlineData("1.975.1", "1.98")]
    [InlineData("8.05.2018", "31.12.2017")]
    [InlineData("31.12.2017", "8.05.2018")]
    [InlineData("1.0 GOG v5", "2.0")]
    [InlineData("1.0 Beta", "1.1 Release")]
    [InlineData("1.0 r9223372036854775808", "1.1 r2")]
    public async Task F28G2_AmbiguousSchemaCannotAuthorizePublicationCleanup(string previousVersion, string offeredVersion)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", previousVersion, "original", binParts: 0);
        var current = await fixture.Publish("11", offeredVersion, "new", [old], binParts: 0);
        Assert.Null(current.Replacement);
        Assert.Equal(GogArchiveCleanupReason.UnclearVersionOrder, Find(await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default), old).Reason);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(current)));
    }

    [Fact]
    public async Task F28G2_RecognizedVersionCannotSupplyMissingInstallerGroup()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "2.0.7.3", "original", group: "", binParts: 0);
        var current = await fixture.Publish("11", "2.0.7.4", "new", [old], group: "installer_windows_en", binParts: 0);
        Assert.False(current.IsReplacementFor(old));
        Assert.Null(current.Replacement);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.Equal(GogArchiveCleanupReason.InsufficientEvidence, Find(preview, old).Reason);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(current)));
    }

    [Theory]
    [InlineData("actual-pair")]
    [InlineData("compatible-candidates")]
    [InlineData("without-import-consent")]
    [InlineData("revoked-import-consent")]
    public async Task F28G2_ImportedCandidateStillNeedsCompatibleChannelAndImportConsent(string scenario)
    {
        using var root = new Fixture();
        var settings = root.Settings with { GogImportedCleanupConsent = scenario == "without-import-consent" ? null : Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var previous = await fixture.AdoptInPlace(version: "0.51 gog v1 RC2", explicitBinding: true,
            installer: "base.exe", platform: GogInstallPlatform.Windows, group: "installer_windows_en");
        var next = await fixture.Publish("11", scenario == "actual-pair" ? "0.52.0" : "0.51 gog v1 RC3", "replacement", [previous],
            installerFileName: "replacement.exe", group: "installer_windows_en", binParts: 0);
        if (scenario == "revoked-import-consent") settings = settings with { GogImportedCleanupConsent = null };
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var row = Find(preview, previous);
        Assert.Equal(scenario == "actual-pair" ? GogArchiveCleanupReason.UnclearVersionOrder :
            scenario == "compatible-candidates" ? GogArchiveCleanupReason.None : GogArchiveCleanupReason.ImportCleanupDisabled, row.Reason);
        Assert.Equal(scenario != "compatible-candidates", !row.IsCandidate);
        await fixture.Store.RunCleanupAsync(settings, [], () => true);
        Assert.Equal(scenario != "compatible-candidates", File.Exists(fixture.PartPath(previous)));
        Assert.True(File.Exists(fixture.PartPath(next)));
    }

    [Fact]
    public async Task F28G2_HistoricalTwelvePairsRemainUnlinkedAfterProviderCheckAndRestart()
    {
        using var fixture = new Fixture(recordChecks: true);
        var ids = Enumerable.Range(100, 10).Select(index => index.ToString(CultureInfo.InvariantCulture)).ToArray();
        using var api = new Api([.. ids, "210", "211"], [ids[0], "210", "211"], checkStore: fixture.Checks);
        var old = new List<GogArchivePackageReceipt>();
        var newer = new List<GogArchivePackageReceipt>();
        foreach (var id in ids.Concat(["210", "211"]))
        {
            var parent = ids.Contains(id) && id != ids[0] ? ids[0] : null;
            var versionA = id == "210" ? "dno_1.0.223_r" : id == "211" ? "0.51 gog v1 RC2" : "Windows 1.7.2.2442 Release";
            var versionB = id == "210" ? "dno_1.0.225_r" : id == "211" ? "0.52.0" : "Windows 1.7.2.2533 Release";
            var entry = "old-" + id + ".exe";
            var prior = id == "211"
                ? await fixture.AdoptInPlace(version: versionA, productId: id, title: "OpenMW", installer: entry, explicitBinding: true,
                    platform: GogInstallPlatform.Windows, group: "installer_windows_en")
                : await fixture.Publish(id, versionA, "old-" + id, parent: parent, group: "installer_windows_en", installerFileName: entry, binParts: 0);
            old.Add(prior);
            var replacement = await fixture.Publish(id, versionB, "new-" + id, parent: parent, group: "installer_windows_en",
                installerFileName: "new-" + id + ".exe", binParts: 0);
            // Recreate receipts published before the comparison could establish an edge.
            EditReceipt(fixture, replacement, json => json.AsObject().Remove("replacement"));
            newer.Add(replacement);
            api.AddProduct(id, "Game " + id, id == ids[0] ? ids.Skip(1).ToArray() : [], api.Group("windows", "en", "installer_windows_en", versionB,
                api.Part("new-" + id + ".exe", "new-" + id)));
        }
        await api.SignInAsync();
        var receipts = old.Concat(newer).ToArray();
        var originals = receipts.ToDictionary(receipt => ReceiptPath(fixture, receipt), receipt => File.ReadAllBytes(ReceiptPath(fixture, receipt)));
        using var monitor = new GogArchiveManifestTests.OpenMonitor(receipts.SelectMany(receipt => PartPaths(fixture, receipt)));
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var reviewed = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        foreach (var previous in old)
        {
            var row = Find(reviewed, previous);
            Assert.Equal(previous.Assignment.ProductId == "211" ? GogArchiveCleanupReason.UnclearVersionOrder : GogArchiveCleanupReason.UnlinkedReplacement, row.Reason);
            Assert.False(row.IsCandidate);
        }
        Assert.Equal(24, overview.Receipts.Count);
        var comparison = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview);
        Assert.Equal(GogArchiveComparisonStatus.Complete, comparison.Status);
        await CleanupInFreshProcess(fixture, fixture.Settings);
        var reopened = await new GogArchiveManifestStore().LoadOverviewAsync(fixture.Settings);
        Assert.All(reopened.Receipts, receipt => { Assert.Null(receipt.Replacement); Assert.Null(receipt.Cleanup); });
        Assert.All(originals, entry => Assert.Equal(entry.Value, File.ReadAllBytes(entry.Key)));
        Assert.All(receipts, receipt => Assert.True(File.Exists(fixture.PartPath(receipt))));
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Fact]
    public async Task F28G2_FourPreviouslyRetiredFamilyGenerationsStayRetired()
    {
        using var fixture = new Fixture();
        var prior = new List<GogArchivePackageReceipt>();
        var current = new List<GogArchivePackageReceipt>();
        foreach (var id in new[] { "100", "101", "102", "103" })
        {
            var parent = id == "100" ? null : "100";
            var old = await fixture.Publish(id, "1.0.49997", "old-" + id, parent: parent, installerFileName: "old-" + id + ".exe", binParts: 0);
            prior.Add(old);
            current.Add(await fixture.Publish(id, "1.0.50034", "new-" + id, [old], parent: parent, installerFileName: "new-" + id + ".exe", binParts: 0));
        }
        await CleanupInFreshProcess(fixture, fixture.Settings);
        var overview = await new GogArchiveManifestStore().LoadOverviewAsync(fixture.Settings);
        Assert.Equal(4, overview.Receipts.Count(receipt => receipt.IsFullyRemoved));
        Assert.All(current, receipt => Assert.NotNull(overview.Receipts.Single(r => r.GenerationId == receipt.GenerationId).Replacement));
        Assert.All(prior, receipt => Assert.False(File.Exists(fixture.PartPath(receipt))));
        Assert.All(current, receipt => Assert.True(File.Exists(fixture.PartPath(receipt))));
    }

    internal static async Task CleanupInFreshProcess(Fixture fixture, DownloadSettings settings)
    {
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
        using (var queue = new DownloadQueueStore(fixture.Root.GetPath("downloads.json")))
        {
            queue.Load();
            queue.Save([]);
        }
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe", fixture.Root.RootPath, "no-checkpoint" })
            info.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 0, stdout + stderr);
    }
}

public sealed partial class GogArchiveDownloadTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28G2_TenFamilyVariantsPublishViaProviderAndPreserveRollback(bool forward)
    {
        using var fixture = new GogArchiveCleanupTests.Fixture(recordChecks: true);
        var settings = fixture.Settings with { KeepGogInstallers = true };
        var ids = Enumerable.Range(100, 10).Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
        const string lower = "Windows 1.7.2.2442 Release", higher = "Windows 1.7.2.2533 Release";
        var priorVersion = forward ? lower : higher;
        var offeredVersion = forward ? higher : lower;
        var originals = new List<GogArchivePackageReceipt>();
        using var api = new Api(ids, [ids[0]], checkStore: fixture.Checks);
        foreach (var (id, index) in ids.Select((id, index) => (id, index)))
        {
            var parent = index == 0 ? null : ids[0];
            originals.Add(await fixture.Publish(id, priorVersion, "old-" + id, parent: parent, group: "installer_windows_en",
                installerFileName: "old-" + id + ".exe", binParts: 0));
            api.AddProduct(id, "Game " + id, index == 0 ? ids.Skip(1).ToArray() : [], api.Group("windows", "en", "installer_windows_en", offeredVersion,
                api.Part("new-" + id + ".exe", "new-" + id)));
            Serve(api, index + 1, "new-" + id + ".exe", "new-" + id);
        }
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(settings);
        var comparison = await api.Inventory.CompareArchiveAsync(fixture.Store, settings, overview);
        var plans = comparison.Variants.Select(row => row.Plan).OfType<GogArchiveUpdatePlan>().ToArray();
        Assert.Equal(10, plans.Length);
        var prepared = await GogArchiveDownloadPlanning.PrepareAsync(api.Inventory, fixture.Store, new(settings, overview, comparison), plans, default);
        Assert.Equal(10, prepared.Count);
        var downloader = new GogQueuedDownloadService(api.Installer);
        foreach (var preparedDownload in prepared)
        {
            var plan = preparedDownload.Download;
            var prior = originals.Single(receipt => receipt.Assignment.ProductId == plan.Product.Id);
            Assert.Equal(GogArchivePredecessor.From(prior), plan.Predecessor);
            var execution = Execution(settings, plan);
            execution = execution with { Job = execution.Job with { ItemId = "archive-" + plan.Product.Id, StoreGameId = plan.Product.Id } };
            var result = await downloader.DownloadAsync(execution, plan.Product.Id, GogInstallPlatform.Windows, null, null, default);
            Assert.Equal(DownloadState.Completed, result.State);
        }
        var persisted = await new GogArchiveManifestStore().LoadOverviewAsync(settings);
        Assert.Equal(20, persisted.Receipts.Count);
        var replacements = persisted.Receipts.Where(receipt => receipt.VersionLabel == offeredVersion).ToArray();
        Assert.Equal(10, replacements.Length);
        foreach (var receipt in replacements)
        {
            var prior = originals.Single(old => old.Assignment.ProductId == receipt.Assignment.ProductId);
            Assert.Equal(forward ? GogArchivePredecessor.From(prior) : null, receipt.Replacement?.Previous);
            Assert.Equal(forward, receipt.Replacement?.Operation != null);
        }
        await GogArchiveCleanupTests.CleanupInFreshProcess(fixture, settings);
        Assert.All(originals, receipt => Assert.Equal(!forward, File.Exists(fixture.PartPath(receipt))));
        Assert.All(replacements, receipt => Assert.True(File.Exists(fixture.PartPath(receipt))));
    }
}
