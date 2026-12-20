using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchivePresentationTests
{
    [Fact]
    public void MixedOffersRetainTheUpdateSignalAndDoNotClaimThatAllVariantsAreCurrent()
    {
        var current = Variant(GogInstallPlatform.Windows, "en", GogArchiveUpdateStatus.Current);
        var uncheckedVariant = Variant(GogInstallPlatform.Linux, "de", GogArchiveUpdateStatus.Unchecked);
        var outdated = Variant(GogInstallPlatform.Windows, "fr", GogArchiveUpdateStatus.Stale);
        var update = Variant(GogInstallPlatform.Linux, "en", GogArchiveUpdateStatus.UpdateAvailable);
        var error = Variant(GogInstallPlatform.Linux, "fr", GogArchiveUpdateStatus.MetadataError);
        var view = GogArchiveInventoryViewModel.SummarizeOffers([current, update, error]);
        Assert.Equal(GogArchiveStrings.Get("Update.UpdateAvailable", "Update available"), view.Text);
        Assert.True(view.Attention);
        Assert.Equal(Text("Unchecked"), GogArchiveInventoryViewModel.SummarizeOffers([current, uncheckedVariant]).Text);
        Assert.Equal(Text("Unchecked"), GogArchiveInventoryViewModel.SummarizeOffers([outdated]).Text);
        Assert.Equal(Text("Unchecked"), GogArchiveInventoryViewModel.SummarizeOffers([]).Text);

        static GogArchiveInventoryViewModel.OverviewVariantRow Variant(GogInstallPlatform platform, string language,
            GogArchiveUpdateStatus status) => new(platform, language, new("11", platform, language, status), []);
    }

    [Fact]
    public async Task PresentationSeparatesPresenceLocalCheckIntegrityAndPendingPublication()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        var path = root.CreateFile("archive/Box/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
        var receipt = Saved(await Adopt(api, setup));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), setup.Store);
        var requests = api.RequestPaths.Count;
        using var monitor = new GogArchiveManifestTests.OpenMonitor([path]);
        await model.LoadAssignments.ExecuteAsync(null);

        Assert.Equal(Text("Unchecked"), model.SelectedProductLocal);
        Assert.Equal(Text("Complete"), model.SelectedOverviewGeneration?.ShortInstallerPresence);
        Assert.Equal("8 B", model.SelectedArchiveSize);
        Assert.Equal(GogArchiveStrings.Get("Manager.IntegrityUnknown", "Contents not checked"), model.SelectedContentStatus);
        Assert.True(model.CheckInstallerIntegrity.CanExecute(null));
        Assert.False(model.RemoveReviewedInstaller.CanExecute(null));
        Assert.Contains(receipt.GenerationId, model.SelectedOverviewGeneration?.ReceiptIdentity);

        var check = setup.Store.CheckLocalInventory(setup.Settings, default);
        model.SetLocalArchiveCheck(check);
        Assert.Equal(Text("LocalOk"), model.SelectedProductLocal);
        Assert.Equal(GogArchiveStrings.Get("Manager.IntegrityUnknown", "Contents not checked"), model.SelectedContentStatus);
        Assert.Empty(model.LocalCheckNotice);

        var assignment = Assert.Single(setup.Snapshot!.Assignments);
        model.SetLocalArchiveCheck(check with
        {
            Status = GogArchiveLocalStatus.Partial,
            Findings = [new(GogArchiveLocalFindingKind.PublicationPending, assignment.RelativePath, assignment)]
        });
        Assert.Equal(Text("Interrupted"), model.SelectedProductLocal);
        Assert.NotEmpty(model.LocalCheckNotice);
        Assert.Contains(GogArchiveStrings.Get("ReceiptProblem.PublicationPending", ""), model.SelectedActionNotice);
        Assert.True(Assert.Single(model.ArchiveRows).LocalAttention);
        Assert.Empty(model.SelectedLocalFindings);
        Assert.False(monitor.HasActivity());
        Assert.Equal(requests, api.RequestPaths.Count);
    }

    [Fact]
    public void TotalUsesObservedBytesAndCountsSharedPartsOnlyOnce()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("Folder/setup.exe", "game");
        root.CreateFile("Folder/setup-1.bin", "data");
        var folder = root.GetPath("Folder");
        using var dir = new LinuxFileSystemHelper.DirectoryHandle(folder, LinuxFileSystemHelper.ReadEntryIdentity(folder)!.Value);
        var stamps = new Dictionary<string, LinuxFileSystemHelper.FileStamp?>
        {
            ["setup.exe"] = dir.ObserveFile("setup.exe"),
            ["setup-1.bin"] = dir.ObserveFile("setup-1.bin")
        };
        var first = CreateSet("11", GogArchivePresenceState.Complete, stamps);
        var second = CreateSet("12", GogArchivePresenceState.Complete, stamps);
        Assert.Equal("8 B", GogArchiveInventoryViewModel.DescribeArchiveSize([first, second], false));
        Assert.StartsWith(GogArchiveStrings.Get("Presentation.SizeAtLeast", "At least {0}").Split('{')[0],
            GogArchiveInventoryViewModel.DescribeArchiveSize([first, second], true));

        var incomplete = CreateSet("11", GogArchivePresenceState.Incomplete,
            new() { ["setup.exe"] = stamps["setup.exe"], ["setup-1.bin"] = null });
        var partial = GogArchiveInventoryViewModel.DescribeArchiveSize([incomplete], false);
        Assert.Contains("4 B", partial);
        Assert.NotEqual("4 B", partial);
        Assert.Equal(Text("SizeUnknown"), GogArchiveInventoryViewModel.DescribeArchiveSize([], false));

        GogArchiveInventoryViewModel.OverviewGenerationRow CreateSet(string product, GogArchivePresenceState state,
            Dictionary<string, LinuxFileSystemHelper.FileStamp?> current)
        {
            var assignment = new GogArchiveAssignment(product, "Game", "Folder");
            var variant = new GogArchiveVariant(GogInstallPlatform.Windows, "en", "group", "1.2",
                stamps.Select(part => new GogArchiveFileMetadata(null, part.Key, part.Value!.Value.Size, new string('A', 32))).ToArray());
            var package = new GogArchivePackageResult(new(product, "Game", null), variant, GogArchiveEvidence.Current,
                stamps.Select(part => new GogArchivePartResult(part.Key, GogArchivePartStatus.Verified, new string('B', 64), part.Value)).ToArray());
            var receipt = GogArchivePackageReceipt.Create(new string('C', 32), assignment, "Folder", package);
            return new(receipt)
            {
                Presence = new(product, "Folder", "setup.exe", state, Receipt: receipt) { CheckedParts = current }
            };
        }
    }

    private static string Text(string key) => GogArchiveStrings.Get("Presentation." + key, key);
}
