using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views;
using Retromind.Tests.Services.Stores.Itch;
using Retromind.ViewModels;
using static Retromind.Tests.Services.Stores.Itch.ItchArchiveStoreTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task F28K11_BrowserFilterUsesThePlatformKeyForMixedAndHtmlOnlyProducts()
    {
        using var fixture = new Fixture();
        using var gog = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (store, settings, _) = SetUpItch(fixture);
        var target = store.Current(settings);
        await F24Publish(fixture.Root, store, settings, target, "mixed-linux", "Linux", 90, 5);
        await F24Publish(fixture.Root, store, settings, target, "mixed-browser", "Browser", 90, 5, platform: "html", upload: 19);
        await F24Publish(fixture.Root, store, settings, target, "browser", "Browser", 90, 5, platform: "html", product: "3");
        using var model = new GogArchiveInventoryViewModel(gog.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: store);
        await model.RefreshItchArchiveAsync();
        model.PlatformFilter = model.OverviewPlatformOptions.Single(option => option.Key == "html");
        Assert.Equal(2, model.GameArchiveRows.Count);
        Assert.All(model.GameArchiveRows, row =>
        {
            var package = Assert.Single(row.Packages);
            Assert.Equal("html", package.PlatformKey);
            Assert.Equal(ItchPlatform.Label("html"), package.Platform);
            Assert.Equal(package.Platform, row.Platform);
        });
        model.PlatformFilter = model.OverviewPlatformOptions.Single(option => option.Key == "Linux");
        Assert.Equal("2", Assert.Single(model.GameArchiveRows).Key.Id);
        model.PlatformFilter = model.OverviewPlatformOptions.Single(option => option.Key == "Windows");
        Assert.Empty(model.GameArchiveRows);
    }

    [Fact]
    public async Task F24_ArchiveFiltersUseMatchingItchVariantsAndPublicationUpdatesSelectionAndCounters()
    {
        using var fixture = new Fixture();
        using var gog = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (store, settings, _) = SetUpItch(fixture);
        var target = store.Current(settings);
        await F24Publish(fixture.Root, store, settings, target, "linux", "linux", 10, 6);
        await F24Publish(fixture.Root, store, settings, target, "windows", "windows", 90, 5, platform: "windows", upload: 18);
        await F24Publish(fixture.Root, store, settings, target, "other", "other", 100, 1, product: "3");
        var calls = new List<long>();
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException("Unexpected HTTP.")));
        var provider = F24Provider(fixture.Root, http, (game, _) =>
        {
            calls.Add(game);
            return Task.FromResult(game == 2 ? F24Uploads(F24Wharf(17, 10, 6), F24Wharf(18, 30, 7, "windows")) :
                throw new ItchException(ItchFailure.Forbidden));
        });
        using var model = new GogArchiveInventoryViewModel(gog.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: store);
        var running = Task.CompletedTask;
        model.ConfigureItchUpdates(provider, product => running = store.CheckUpdatesAsync(settings, provider, product,
            model.ApplyItchUpdateBatch, default), () => { });
        await model.RefreshItchArchiveAsync();
        Assert.Equal(2, model.GameArchiveRows.Count);
        Assert.All(model.GameArchiveRows, row => Assert.All(row.Packages, package => Assert.Equal(ItchArchiveUpdateStatus.Unchecked, package.Update.Status)));
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "Unchecked");
        Assert.Equal(2, model.GameArchiveRows.Count);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "NotComparable");
        Assert.Empty(model.GameArchiveRows);
        model.StatusFilter = null;
        var selected = model.GameArchiveRows.Single(row => row.Key.Id == "2");
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(() =>
        {
            var menu = GogArchiveInventoryView.CreateProductContextMenu(model, selected, false);
            var command = menu.ItemsSource!.Cast<MenuItem>().Single(item => ReferenceEquals(item.Command, model.CheckItchProductUpdates));
            Assert.Equal(GameArchiveStrings.SearchItchProductUpdates, command.Header);
            Assert.NotEqual(GogArchiveStrings.SearchProductUpdates, command.Header);
            Assert.True(command.IsVisible);
        });
        model.SelectedGameArchiveRow = selected;
        model.SelectedItchPackage = selected.Packages.Single(row => row.Platform == "Linux");
        var packageKey = model.SelectedItchPackage.Key;
        model.CheckItchProductUpdates.Execute(selected);
        await running;
        Assert.Equal([2L], calls);
        Assert.Equal(packageKey, model.SelectedItchPackage?.Key);
        Assert.Equal(ItchArchiveUpdateStatus.Current, model.SelectedItchPackage!.Update.Status);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, model.SelectedItchPackages.Single(row => row.Platform == "Windows").Update.Status);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "UpdateAvailable");
        Assert.Equal("2", Assert.Single(model.GameArchiveRows).Key.Id);
        Assert.Equal("Windows", Assert.Single(model.SelectedItchPackages).Platform);
        model.PlatformFilter = model.OverviewPlatformOptions.Single(option => option.Key == "Linux");
        Assert.Empty(model.GameArchiveRows);
        model.PlatformFilter = null;
        Assert.Equal("Windows", Assert.Single(model.SelectedItchPackages).Platform);
        model.TitleSearch = "no matching product";
        model.CheckItchArchiveUpdates.Execute(null);
        await running;
        Assert.Equal(3, calls.Count);
        Assert.Contains(3L, calls);
        model.TitleSearch = "";
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "MetadataError");
        Assert.Equal("3", Assert.Single(model.GameArchiveRows).Key.Id);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "Current");
        Assert.Equal("Linux", Assert.Single(model.SelectedItchPackages).Platform);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "UpdateAvailable");
        await F24Publish(fixture.Root, store, settings, target, "newwin", "new", 30, 7, platform: "windows", upload: 18);
        await model.RefreshItchArchiveAsync("2");
        Assert.Empty(model.GameArchiveRows);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "Current");
        Assert.Equal("2", Assert.Single(model.GameArchiveRows).Key.Id);
        Assert.Equal(3, model.SelectedItchPackages.Count);
        Assert.All(model.SelectedItchPackages, row => Assert.Equal(ItchArchiveUpdateStatus.Current, row.Update.Status));
        Assert.Empty(gog.RequestPaths);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "NotComparable");
        Assert.Empty(model.GameArchiveRows);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "Unchecked");
        Assert.Empty(model.GameArchiveRows);

        using var reopened = new GogArchiveInventoryViewModel(gog.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: store);
        reopened.ConfigureItchUpdates(provider, _ => throw new InvalidOperationException(), () => { });
        await reopened.RefreshItchArchiveAsync();
        Assert.All(reopened.GameArchiveRows.Single(row => row.Key.Id == "2").Packages,
            package => Assert.Equal(ItchArchiveUpdateStatus.Current, package.Update.Status));
        Assert.Equal(3, calls.Count);
        reopened.InvalidateItchAccount();
        Assert.True(reopened.CheckItchArchiveUpdates.CanExecute(null));
        Assert.All(reopened.GameArchiveRows.SelectMany(row => row.Packages), package =>
        {
            Assert.True(package.Entry.Available);
            Assert.Equal(ItchArchiveUpdateStatus.Unchecked, package.Update.Status);
        });
    }

    [Fact]
    public async Task F25_TargetedPublicationPreservesOtherRowsAndNotifiesChangedAvailability()
    {
        using var fixture = new Fixture();
        using var gog = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (store, settings, _) = SetUpItch(fixture);
        var target = store.Current(settings);
        await F24Publish(fixture.Root, store, settings, target, "old", "old", 90, 5);
        await F24Publish(fixture.Root, store, settings, target, "other", "other", 100, 1, product: "3");
        using var model = new GogArchiveInventoryViewModel(gog.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: store);
        await model.RefreshItchArchiveAsync();
        var other = model.GameArchiveRows.Single(row => row.Key.Id == "3");
        var notifications = new List<string?>();
        model.ItchArchiveChanged = notifications.Add;
        var published = await F24Publish(fixture.Root, store, settings, target, "new", "new", 10, 6);
        await model.RefreshItchArchiveAsync("2");
        Assert.Same(other, model.GameArchiveRows.Single(row => row.Key.Id == "3"));
        Assert.Equal(2, model.GameArchiveRows.Single(row => row.Key.Id == "2").Packages.Count);
        Assert.Empty(notifications);
        File.Delete(Path.Combine(published.Directory.Path, Path.GetFileName(published.Receipt.PackagePath)));
        await model.RefreshItchArchiveAsync("2");
        Assert.Equal(["2"], notifications);
        Assert.Same(other, model.GameArchiveRows.Single(row => row.Key.Id == "3"));
        Assert.False(model.GameArchiveRows.Single(row => row.Key.Id == "2").Packages
            .Single(package => package.Entry.Receipt.Generation == published.Receipt.Generation).Entry.Available);
    }

}
