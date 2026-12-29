using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveDownloadTests
{
    [Theory]
    [InlineData("1165805924", "close_encounters")]
    [InlineData("1841936124", "speedy_recovery")]
    public async Task F28H_DuplicateIdenticalProductEntriesCanBeVerifiedAndDownloaded(string product, string suffix)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["1940028140", product], ["1940028140"]);
        var name = "setup_two_point_hospital_" + suffix + "_0.73_(60133).exe";
        api.AddProduct("1940028140", "Two Point Hospital", [product], api.Group("windows", "en", "installer_windows_en", "0.73", api.Part("setup.exe", "base")));
        var part = api.Part(name, "expansion", fileId: "en1installer0");
        api.AddProduct(product, suffix, [], api.Group("windows", "en", "installer_windows_en", "0.73", part, part));
        // Public product responses have no count field; both duplicate objects are identical.
        api.Responses["/products/" + product] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
            {
                id = product, title = suffix, base_product = new { id = "1940028140" },
                downloads = new { installers = new[] { new { os = "windows", language = "en", id = "installer_windows_en", version = "0.73", files = new[] { part, part } } } }
            }), Encoding.UTF8, "application/json")
        };
        root.CreateFile("archive/Game/setup.exe", "base");
        root.CreateFile("archive/Game/" + name, "expansion");
        var setup = await Prepare(root, api, new("1940028140", "Two Point Hospital", "Game"),
            new(product, suffix, "Game", "1940028140", InstallerSets: [new("Game", name)]));
        var adopted = await Adopt(api, setup);
        var receipt = Assert.Single(adopted.Items, item => item.ProductId == product && item.Status == GogArchiveAdoptionStatus.Saved).Receipt!;
        Assert.Single(receipt.Files);
        Assert.Equal(GogArchiveReceiptEvidence.Provider, receipt.Evidence);
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var comparison = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview, product,
            onlySelected: true, includeCurrentDownload: true);
        var row = Assert.Single(comparison.Variants, row => row.ProductId == product);
        Assert.Equal(GogArchiveUpdateStatus.Current, row.Status);
        Assert.Single(row.Plan!.Offer.Files);
        var direct = await api.Installer.ResolveInstallerPackageAsync(product, GogInstallPlatform.Windows, default);
        Assert.Single(direct!.Files);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing", true)]
    [InlineData("unavailable", true)]
    [InlineData("http404", true)]
    [InlineData("http500", false)]
    [InlineData("invalid", false)]
    [InlineData("wrong-name", false)]
    [InlineData("conflicting-duplicate", false)]
    public async Task F28H_OnlyExplicitChecksumAbsenceCanAuthorizeRestrictedManualDownload(string scenario, bool allowed)
    {
        using var fixture = new GogArchiveCleanupTests.Fixture(enableCleanup: false);
        using var api = new Api(["11"], ["11"]);
        var part = api.Part("setup.sh", "game", checksum: scenario != "missing", fileId: "en1installer0");
        var group = api.Group("linux", "en", "group", "1", part);
        if (scenario == "conflicting-duplicate")
        {
            var copy = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(part))!.AsObject();
            copy["size"] = 999;
            group = api.Group("linux", "en", "group", "1", part, copy);
        }
        api.AddProduct("11", "Game", [], group);
        if (scenario == "unavailable") api.Responses["/checksum/1"] = () => new(HttpStatusCode.OK) { Content = new StringContent("<file available=\"0\"/>", Encoding.UTF8, "application/xml") };
        if (scenario == "invalid") api.Responses["/checksum/1"] = () => new(HttpStatusCode.OK) { Content = new StringContent("<file md5=\"bad\" total_size=\"4\"/>", Encoding.UTF8, "application/xml") };
        if (scenario == "wrong-name") api.Responses["/checksum/1"] = () => new(HttpStatusCode.OK) { Content = new StringContent($"<file name=\"other.sh\" md5=\"{Md5("game")}\" total_size=\"4\"/>", Encoding.UTF8, "application/xml") };
        if (scenario == "http404" || scenario == "http500") api.Responses["/checksum/1"] = () => new(scenario == "http404" ? HttpStatusCode.NotFound : HttpStatusCode.InternalServerError);
        Serve(api, 1, "setup.sh", "game");
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var result = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11", onlySelected: true, includeCurrentDownload: true);
        var row = Assert.Single(result.Variants);
        Assert.Equal(GogArchiveUpdateStatus.Unverifiable, row.Status);
        Assert.Null(row.ObservedOffer);
        if (!allowed) { Assert.Null(row.Plan); return; }
        Assert.Equal(GogArchivePlanKind.RestrictedArchiveOffer, row.Plan!.Kind);
        var prepared = Assert.Single(await GogArchiveDownloadPlanning.PrepareAsync(api.Inventory, fixture.Store,
            new(fixture.Settings, overview, result), [row.Plan], default));
        var download = prepared.Download;
        Assert.Equal(GogArchiveDownloadReason.RestrictedArchiveOffer, download.Reason);
        Assert.Null(download.CleanupConsent);
        var outcome = await new GogQueuedDownloadService(api.Installer).DownloadAsync(Execution(fixture.Settings, download),
            "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, outcome.State);
        var receipt = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts);
        Assert.Equal(GogArchiveReceiptEvidence.LocalDownload, receipt.Evidence);
        Assert.Null(Assert.Single(receipt.Files).ProviderMd5);
        Assert.Null(receipt.Cleanup);
        Assert.Empty(receipt.Replaces);
        // Checksum evidence can become available later. Verify the same files in place.
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "group", "1", api.Part("setup.sh", "game", fileId: "en1installer0")));
        var manifest = await fixture.Store.LoadAsync(fixture.Settings);
        var verified = await Adopt(api, new(fixture.Store, fixture.Settings, manifest));
        Assert.Contains(verified.Items, item => item.Receipt?.Evidence == GogArchiveReceiptEvidence.Provider);
        Assert.Single(Directory.GetFiles(fixture.Archive, "setup.sh", SearchOption.AllDirectories));
    }
}

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task F28H_UnclearDlcOrderRequiresCurrentReplacementAndRejectsRollbackOrIdenticalBytes()
    {
        using var f = new Fixture(enableCleanup: false, recordChecks: true);
        var old = await f.Publish("11", "1.0", "old", installerFileName: "base-old.exe");
        await f.Publish("11", "2.0", "new", installerFileName: "base-new.exe");
        var dlc = await f.Publish("22", "old label", "old dlc", parent: "11", installerFileName: "dlc-old.exe");
        var replacement = await f.Publish("22", "new label", "new dlc", parent: "11", installerFileName: "dlc-new.exe");
        await f.Publish("33", "old label", "same", parent: "11", installerFileName: "same-old.exe");
        var rename = await f.Publish("33", "new label", "same", parent: "11", installerFileName: "same-new.exe");
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        var index = new GogArchiveManifestStore.RemovalIndex(preview);
        var main = await index.PrepareAsync(f.Settings, "11", old.GenerationId, q.Manager.GetManualArchiveUse);
        Assert.All(await index.PrepareFamilyAsync(f.Store, f.Settings, preview, main, q.Manager, default),
            choice => Assert.False(choice.CanSelect));

        var account = new string('A', 64);
        void Observe(GogArchivePackageReceipt receipt)
        {
            var now = DateTimeOffset.UtcNow;
            f.Checks.RecordOffers(GogArchiveTarget.Capture(f.Settings), preview.Overview.CheckBinding!, account,
                [new(receipt.Assignment.ProductId, receipt.Platform, receipt.Language, receipt.GroupId, receipt.VersionLabel,
                    receipt.PackageRevision, "basis", [receipt.GenerationId], receipt.GenerationId, GogArchiveUpdateStatus.Current, now, now)]);
        }

        Observe(replacement);
        Observe(rename);
        Assert.All(await index.PrepareFamilyAsync(f.Store, f.Settings, preview, main, q.Manager, default, new string('B', 64)),
            choice => Assert.False(choice.CanSelect));
        var choices = await index.PrepareFamilyAsync(f.Store, f.Settings, preview, main, q.Manager, default, account);
        var selected = Assert.Single(choices, choice => choice.CanSelect);
        Assert.Equal(dlc.GenerationId, selected.Plan!.Key.Package);
        Assert.True(selected.UnclearOrder);
        Assert.False(selected.CanSelectAll);
        Observe(dlc);
        var result = await index.RemoveFamilyAsync(f.Store, f.Settings, preview, main, [new(selected)], q.Manager, () => true, default);
        Assert.NotEqual(ArchiveRemovalBlock.None, result.Block);
        Assert.Equal(0, result.Removed);
        Assert.True(File.Exists(f.PartPath(dlc)));
        Assert.True(File.Exists(f.PartPath(old)));
    }

    [Theory]
    [InlineData("2.0.0", false)]
    [InlineData("1.9", false)]
    [InlineData("new label", true)]
    public async Task F28H_IndividualDlcRemovalDistinguishesUnknownOrderFromEqualityAndRollback(string offeredVersion, bool selectable)
    {
        using var f = new Fixture(enableCleanup: false, recordChecks: true);
        var old = await f.Publish("11", "1.0", "base old", installerFileName: "base-old.exe");
        await f.Publish("11", "2.0", "base new", installerFileName: "base-new.exe");
        var dlc = await f.Publish("22", "2.0", "dlc old", parent: "11", installerFileName: "dlc-old.exe");
        var replacement = await f.Publish("22", offeredVersion, "dlc new", parent: "11", installerFileName: "dlc-new.exe");
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        var index = new GogArchiveManifestStore.RemovalIndex(preview);
        var main = await index.PrepareAsync(f.Settings, "11", old.GenerationId, q.Manager.GetManualArchiveUse);
        var account = new string('A', 64);
        var now = DateTimeOffset.UtcNow;
        f.Checks.RecordOffers(GogArchiveTarget.Capture(f.Settings), preview.Overview.CheckBinding!, account,
            [new("22", replacement.Platform, replacement.Language, replacement.GroupId, replacement.VersionLabel,
                replacement.PackageRevision, "basis", [replacement.GenerationId], replacement.GenerationId, GogArchiveUpdateStatus.Current, now, now)]);

        var choices = await index.PrepareFamilyAsync(f.Store, f.Settings, preview, main, q.Manager, default, account);
        var choice = Assert.Single(choices, item => item.Installer.Receipt?.GenerationId == dlc.GenerationId);
        Assert.Equal(selectable, choice.CanSelect);
        Assert.False(choice.CanSelectAll);
        Assert.Equal(selectable, choice.UnclearOrder);
        var result = await index.RemoveFamilyAsync(f.Store, f.Settings, preview, main, [new(choice)], q.Manager, () => true, default);
        Assert.Equal(selectable ? (ArchiveRemovalBlock.None, 2) : (ArchiveRemovalBlock.StaleMetadata, 0), result);
        Assert.Equal(!selectable, File.Exists(f.PartPath(old)));
        Assert.Equal(!selectable, File.Exists(f.PartPath(dlc)));
        Assert.True(File.Exists(f.PartPath(replacement)));
    }

    [Fact]
    public async Task F28H_FamilyRemovalOffersOlderChildrenAndPreservesCurrentAndUnchangedDlc()
    {
        using var f = new Fixture(enableCleanup: false);
        var old = await f.Publish("11", "1.7.2.2442 Release", "old", installerFileName: "base-old.exe");
        var next = await f.Publish("11", "1.7.2.2533 Release", "new", installerFileName: "base-new.exe");
        var dlc = await f.Publish("22", "1.7.2.2442 Release", "dlc old", parent: "11", installerFileName: "dlc-old.exe");
        var replacement = await f.Publish("22", "1.7.2.2533 Release", "dlc new", parent: "11", installerFileName: "dlc-new.exe");
        var unchanged = await f.Publish("33", "1.0", "unchanged", parent: "11", installerFileName: "unchanged.exe");
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var index = new GogArchiveManifestStore.RemovalIndex(preview);
        var main = await index.PrepareAsync(f.Settings, "11", old.GenerationId, q.Manager.GetManualArchiveUse);
        Assert.True(main.CanPlan, main.Block.ToString());
        var choices = await index.PrepareFamilyAsync(f.Store, f.Settings, preview, main, q.Manager, default);
        var selected = Assert.Single(choices, choice => choice.CanSelectAll);
        Assert.Equal(dlc.GenerationId, selected.Plan!.Key.Package);
        Assert.Equal(replacement.GenerationId, selected.Replacement!.GenerationId);
        Assert.Contains(choices, choice => choice.Installer.Receipt?.GenerationId == unchanged.GenerationId &&
            choice.Protection == GogFamilyRemovalProtection.NoReplacement && !choice.CanSelect);
        var result = await index.RemoveFamilyAsync(f.Store, f.Settings, preview, main, [new(selected, Bulk: true)], q.Manager, () => true, default);
        Assert.True(result == (ArchiveRemovalBlock.None, 2), $"{result}; older DLC exists: {File.Exists(f.PartPath(dlc))}; main exists: {File.Exists(f.PartPath(old))}");
        var remaining = await f.Store.LoadOverviewAsync(f.Settings);
        Assert.Equal(new[] { next.GenerationId, replacement.GenerationId, unchanged.GenerationId }.Order(), remaining.Receipts.Select(receipt => receipt.GenerationId).Order());
        Assert.All(remaining.Receipts, receipt => Assert.True(File.Exists(f.PartPath(receipt))));
    }
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(9)]
    public async Task F28I01_BulkDlcSelectionRequiresTheExactStoredPredecessor(int linked)
    {
        using var f = new Fixture(enableCleanup: false);
        var main = await f.Publish("11", "1.7.2.2442 Release", "old", installerFileName: "base-old.exe");
        await f.Publish("11", "1.7.2.2533 Release", "new", installerFileName: "base-new.exe");
        for (var index = 0; index < 9; index++)
        {
            var id = (101 + index).ToString();
            await f.Publish(id, "1.7.2.2442 Release", "old", parent: "11", installerFileName: $"old-{id}.exe");
            var newer = await f.Publish(id, "1.7.2.2533 Release", "new", parent: "11", installerFileName: $"new-{id}.exe");
            Assert.Single(newer.Replaces);
            if (index >= linked)
                File.WriteAllText(Path.Combine(f.Archive, newer.Assignment.RelativePath, newer.FileName),
                    System.Text.Json.JsonSerializer.Serialize(newer with { Replacement = null },
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
                        {
                            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                        }));
        }
        var protectedDlc = await f.Publish("201", "1", "unchanged", parent: "11", installerFileName: "unchanged.exe");
        var otherLanguage = await f.Publish("202", "1", "other language", parent: "11", language: "de", installerFileName: "other.exe");
        using var monitored = new GogArchiveManifestTests.OpenMonitor(Directory.EnumerateFiles(f.Archive, "*.exe", SearchOption.AllDirectories));
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        var removal = new GogArchiveManifestStore.RemovalIndex(preview);
        var plan = await removal.PrepareAsync(f.Settings, "11", main.GenerationId, q.Manager.GetManualArchiveUse);
        var choices = await removal.PrepareFamilyAsync(f.Store, f.Settings, preview, plan, q.Manager, default);

        Assert.Equal(20, choices.Length);
        Assert.Equal(9, choices.Count(choice => choice.CanSelect));
        Assert.Equal(linked, choices.Count(choice => choice.CanSelectAll));
        Assert.Contains(choices, choice => choice.Installer.Receipt?.GenerationId == protectedDlc.GenerationId &&
            choice.Protection == GogFamilyRemovalProtection.NoReplacement);
        Assert.Contains(choices, choice => choice.Installer.Receipt?.GenerationId == otherLanguage.GenerationId &&
            choice.Protection == GogFamilyRemovalProtection.Incompatible);
        Assert.False(monitored.HasActivity());
        if (linked < 9)
        {
            var historical = choices.First(choice => choice.CanSelect && !choice.CanSelectAll);
            Assert.Equal((ArchiveRemovalBlock.StaleMetadata, 0), await removal.RemoveFamilyAsync(f.Store, f.Settings,
                preview, plan, [new(historical, Bulk: true)], q.Manager, () => true, default));
            Assert.True(File.Exists(f.PartPath(main)));
        }
    }

}
