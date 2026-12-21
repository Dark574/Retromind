using Retromind.Services.Stores.Gog;
using Retromind.Resources;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task F14_InstallerTableKeepsExactSelectionAcrossSearchAndFilters()
    {
        using var f = new Fixture();
        var original = await f.Publish("1598952307", "5.44c+december_ee_updates", "previous");
        var replacement = await f.Publish("1598952307", "5.44c+1.6ee", "different", [original]);
        var linux = await f.Publish("1598952307", "1.0", "linux", platform: GogInstallPlatform.Linux);
        await f.Publish("11", "2.0", "single");
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), f.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.TitleSearch = "11";
        Assert.Single(vm.GameArchiveRows);
        Assert.Empty(vm.SelectedInstallerCleanup);
        vm.TitleSearch = "1598952307";
        Assert.Equal(3, vm.SelectedInstallerSets.Count);
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == original.GenerationId);
        Assert.Equal(GogArchiveStrings.Get("Cleanup.Reason.UnclearVersionOrder", ""), vm.SelectedInstallerCleanup);
        Assert.DoesNotContain(vm.SelectedInstallerCleanup, vm.SelectedCleanupDetails);
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == replacement.GenerationId);
        var previousSelection = vm.SelectedOverviewGeneration;
        vm.CleanupFilter = vm.OverviewCleanupOptions.Single(r => r.Key == "Multiple");
        Assert.Equal(2, vm.SelectedInstallerSets.Count);
        Assert.Same(previousSelection, vm.SelectedOverviewGeneration);
        vm.TitleSearch = "no match";
        Assert.Empty(vm.GameArchiveRows);
        vm.TitleSearch = "";
        Assert.Single(vm.GameArchiveRows);
        Assert.Equal("Multiple", vm.CleanupFilter.Key);
        vm.CleanupFilter = null;
        vm.PlatformFilter = vm.OverviewPlatformOptions.Single(r => r.Key == "Linux");
        Assert.Equal(linux.GenerationId, Assert.Single(vm.SelectedInstallerSets).Key);
        Assert.Equal(linux.GenerationId, vm.SelectedOverviewGeneration!.Key);
        vm.SelectedOverviewGeneration = previousSelection;
        Assert.Equal(linux.GenerationId, vm.SelectedOverviewGeneration!.Key);
        Assert.Empty(vm.SelectedInstallerCleanup);
    }

    [Fact]
    public async Task F14_ConfirmedCurrentGenerationHasNoAmbiguousPredecessorWarning()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "5.44c+december_ee_updates", "previous");
        var current = await f.Publish("11", "5.44c+1.6ee", "different", [old]);
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), f.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.SetKnownArchiveUpdates(new(f.Settings, await f.Store.LoadOverviewAsync(f.Settings),
            new(GogArchiveComparisonStatus.Complete, api.Inventory.ComparisonAccountGeneration, [],
                [new("11", GogInstallPlatform.Windows, "en", GogArchiveUpdateStatus.Current, current.VersionLabel)
                    { MatchingGeneration = current.GenerationId }], new(0, 0, 0, 0, 0, TimeSpan.Zero))));
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(set => set.Key == current.GenerationId);
        Assert.Empty(vm.SelectedInstallerCleanup);
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(set => set.Key == old.GenerationId);
        Assert.Equal(GogArchiveStrings.Get("Cleanup.Reason.UnclearVersionOrder", ""), vm.SelectedInstallerCleanup);
        Assert.Contains(GogArchiveStrings.Get("Presentation.DifferentOffer", ""), vm.SelectedInstallerOffer);
    }
}
