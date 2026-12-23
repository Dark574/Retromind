using Avalonia.Threading;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task F28B_FilterChangedDuringPublicationUsesTheLatestSelectionAndResult()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "first", platform: GogInstallPlatform.Linux);
        var old = await fixture.Publish("22", "1.0", "second", platform: GogInstallPlatform.Linux);
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(fixture, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            vm.TitleSearch = "Game 11";
            var next = await fixture.Publish("22", "2.0", "replacement", [old], GogInstallPlatform.Linux);
            var interacted = false;
            vm.PropertyChanged += (_, args) =>
            {
                if (interacted || args.PropertyName != nameof(vm.InstallerPresence)) return;
                interacted = true;
                vm.TitleSearch = "Game 22";
            };
            vm.ArchivePublished(await fixture.Destination("22"));
            await DrainArchiveLoads(vm);
            Assert.True(interacted);
            Assert.Equal("Game 22", vm.TitleSearch);
            var selected = Assert.Single(vm.GameArchiveRows);
            Assert.Equal("22", selected.Key.Id);
            Assert.Same(selected, vm.SelectedGameArchiveRow);
            Assert.Contains(vm.SelectedInstallerSets, row => row.Key == next.GenerationId);
            Assert.Equal(1, vm.MatchingGameArchiveProducts);
            Assert.Empty(api.RequestPaths);
        });
    }

    [Fact]
    public async Task PublicationAndCleanupShareOneLoadAndPreserveTheView()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "base");
        var dlc = await fixture.Publish("12", "1.0", "dlc", parent: "11");

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(fixture, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            vm.ToggleDlcGroup.Execute(vm.ArchiveRows.Single());
            vm.TitleSearch = "Game";
            vm.SelectedArchiveRow = vm.ArchiveRows.Single(row => row.Product.Id == "12");
            var filter = vm.CleanupFilter;
            var loads = ObserveArchiveLoads(vm);

            Dispatcher.UIThread.Post(vm.ArchivePublished);
            Dispatcher.UIThread.Post(() => vm.RefreshCleanupResults(GogArchiveCleanupRun.Finished));
            await DrainArchiveLoads(vm);

            _ = Assert.Single(loads);
            Assert.Equal("Game", vm.TitleSearch);
            Assert.Same(filter, vm.CleanupFilter);
            Assert.Equal("12", vm.SelectedArchiveRow?.Product.Id);
            Assert.Equal(dlc.GenerationId, vm.SelectedOverviewGeneration?.Receipt?.GenerationId);
            vm.TitleSearch = string.Empty;
            Assert.Equal(2, vm.ArchiveRows.Count);
            Assert.Empty(api.RequestPaths);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AChangeDuringALoadGetsAnotherLoadUnlessTheWindowCloses(bool cancel, bool close)
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "base");
        var manifest = await fixture.Store.LoadAsync(fixture.Settings);
        var folder = fixture.Root.CreateDirectory("Archive", "Newest");

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(fixture, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            var loads = ObserveArchiveLoads(vm);
            var changed = false;
            vm.PropertyChanged += (_, args) =>
            {
                if (changed || args.PropertyName != nameof(vm.InstallerPresence)) return;
                changed = true;
                Assert.True(vm.LoadAssignments.IsRunning);
                // The worker has read the older snapshot and the UI has yet to finish applying it.
                var saved = fixture.Store.SaveAsync(fixture.Settings, manifest,
                    new("22", "Latest revision", Path.GetFileName(folder))).GetAwaiter().GetResult();
                Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
                vm.RefreshCleanupResults(GogArchiveCleanupRun.Finished);
                if (close) vm.Dispose();
                else if (cancel) vm.LoadAssignments.Cancel();
            };

            vm.ArchivePublished();
            await DrainArchiveLoads(vm);
            Assert.True(changed);
            Assert.Equal(close ? 1 : 2, loads.Count);
            Assert.Equal(!close, vm.OverviewProducts.Any(row => row.Id == "22" && row.Title == "Latest revision"));
        });
    }

    [Fact]
    public async Task AQueuedRefreshFollowsTheConfiguredArchiveAndHandlesAnUnavailableMedium()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "base");
        var other = fixture.Root.CreateDirectory("OtherArchive");
        Directory.CreateDirectory(Path.Combine(other, "Other Game"));
        var otherSettings = GogArchiveVolume.Confirm(fixture.Settings with { GogArchiveDirectory = other });
        var save = await fixture.Store.SaveAsync(otherSettings, await fixture.Store.LoadAsync(otherSettings),
            new("22", "Other Game", "Other Game"));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, save.Status);
        var settings = fixture.Settings;

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
                () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store);
            await vm.LoadAssignments.ExecuteAsync(null);
            Assert.Equal("11", Assert.Single(vm.OverviewProducts).Id);

            vm.ArchivePublished();
            settings = otherSettings;
            vm.RefreshConfiguredArchive();
            await DrainArchiveLoads(vm);
            Assert.Equal(other, vm.Root);
            Assert.Equal("22", Assert.Single(vm.OverviewProducts).Id);

            Directory.Move(other, other + "-detached");
            vm.ArchivePublished();
            await DrainArchiveLoads(vm);
            Assert.Empty(vm.OverviewProducts);
            Assert.NotEmpty(vm.OverviewStatus);

            Directory.Move(other + "-detached", other);
            vm.ArchivePublished();
            await DrainArchiveLoads(vm);
            Assert.Equal("22", Assert.Single(vm.OverviewProducts).Id);

            var previous = vm.LoadAssignments.ExecutionTask;
            vm.ArchivePublished();
            vm.Dispose();
            await DrainArchiveLoads(vm);
            Assert.Same(previous, vm.LoadAssignments.ExecutionTask);
        });
    }

    private static GogArchiveInventoryViewModel CreateRefreshModel(Fixture fixture, GogArchiveInventoryTests.Fixture api) =>
        new(api.Inventory, () => fixture.Settings, () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store);

    private static HashSet<Task> ObserveArchiveLoads(GogArchiveInventoryViewModel vm)
    {
        var loads = new HashSet<Task>();
        var current = vm.LoadAssignments.ExecutionTask;
        vm.LoadAssignments.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.LoadAssignments.ExecutionTask) &&
                vm.LoadAssignments.ExecutionTask is { } task && !ReferenceEquals(task, current))
                loads.Add(task);
        };
        return loads;
    }

    private static async Task NotifyArchiveAndWait(GogArchiveInventoryViewModel vm)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            vm.ArchivePublished();
            await DrainArchiveLoads(vm);
        });
    }

    private static async Task WaitForArchiveRefresh(GogArchiveInventoryViewModel vm)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(() => DrainArchiveLoads(vm));
    }

    private static async Task DrainArchiveLoads(GogArchiveInventoryViewModel vm)
    {
        Task? previous = null;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        while (vm.LoadAssignments.ExecutionTask is { } current && !ReferenceEquals(current, previous))
        {
            previous = current;
            await current.WaitAsync(TimeSpan.FromSeconds(10));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }
}
