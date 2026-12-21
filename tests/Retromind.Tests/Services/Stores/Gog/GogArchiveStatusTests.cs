using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveStatusTests
{
    [Fact]
    public async Task InitialCheckCompletePartialCancelledUnavailableAndStaleRemainDistinct()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], [], signedIn: false);
        root.CreateDirectory("archive", "Game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var settings = setup.Settings;
        var health = new LibraryHealthService(root.GetPath(), root.GetPath("Library"));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        var states = new List<GogArchiveLocalStatus>();
        health.ArchiveChecked += () =>
        {
            var (latest, success) = health.ArchiveChecks;
            states.Add(latest!.Status);
            model.SetLocalArchiveCheck(latest, successful: success);
        };
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.False(model.HasLocalArchiveCheck);
        Assert.Empty(model.LocalTotals);
        Assert.Empty(model.LastSuccessfulLocalCheck);
        Assert.Equal(GogArchiveStrings.Get("Manager.LocalNotChecked", "Local archive not yet checked"), model.LocalArchiveSummary);

        var complete = await health.CheckArchiveAsync(settings, default);
        Assert.Equal(new[] { GogArchiveLocalStatus.Running, GogArchiveLocalStatus.Complete }, states);
        Assert.Empty(complete.Findings);
        Assert.Equal(GogArchiveStrings.Get("Manager.LocalClear", "No local findings"), Assert.Single(model.ArchiveRows).LocalStatus);
        Assert.Equal(GogArchiveStrings.Get("Presentation.Missing", "Missing"), model.SelectedProductLocal);
        var lastSuccessful = model.LastSuccessfulLocalCheck;
        Assert.NotEmpty(lastSuccessful);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => health.CheckArchiveAsync(settings, new CancellationToken(true)));
        Assert.Equal(GogArchiveLocalStatus.Cancelled, health.LastArchiveCheck!.Status);
        Assert.Equal(lastSuccessful, model.LastSuccessfulLocalCheck);
        Assert.Empty(model.LocalTotals);
        model.SetLocalArchiveCheck(complete with { Status = GogArchiveLocalStatus.Partial, CheckedAt = complete.CheckedAt.AddHours(1) });
        Assert.Equal(GogArchiveStrings.Get("Manager.LocalUnknown", "Local status unknown"), Assert.Single(model.ArchiveRows).LocalStatus);
        Assert.Equal(lastSuccessful, model.LastSuccessfulLocalCheck);
        Assert.NotEmpty(model.LocalTotals);

        model.SetLocalArchiveCheck(complete);
        root.CreateFile("archive/Game/setup_changed.sh", "bytes");
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(GogArchiveStrings.Get("Manager.LocalStale", "Local check is out of date. Run it again."), model.LocalArchiveSummary);
        Assert.Empty(model.LocalTotals);
        Assert.Equal(lastSuccessful, model.LastSuccessfulLocalCheck);

        await health.CheckArchiveAsync(settings, default);
        Assert.Equal(1, model.AffectedArchiveProducts);
        Assert.Single(model.SelectedLocalFindings);
        var disconnected = root.GetPath("disconnected");
        Directory.Move(root.GetPath("archive"), disconnected);
        Directory.CreateDirectory(root.GetPath("archive"));
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Empty(model.LocalTotals);
        Assert.False(model.ShowArchiveTable);
        await health.CheckArchiveAsync(settings, default);
        Assert.Equal(GogArchiveLocalStatus.Unavailable, health.LastArchiveCheck!.Status);
        Assert.Empty(model.LocalTotals);

        settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = disconnected });
        model.Root = disconnected;
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.False(model.HasLocalArchiveCheck);
        Assert.Empty(model.LastSuccessfulLocalCheck);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task CountsSeparateOwnedFindingsFromAmbiguousSetsAndFolderContext()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], [], signedIn: false);
        root.CreateFile("archive/Shared/setup_base.exe", "game");
        root.CreateFile("archive/Shared/setup_base-1.bin", "part");
        root.CreateFile("archive/Shared/base.sh", "game");
        root.CreateFile("archive/Shared/setup_ambiguous.sh", "no exact owner");
        root.CreateFile("archive/New/setup_other.exe", "installer");
        root.CreateFile("archive/New/setup_other-1.bin", "part");
        var setup = await Prepare(root, api,
            new("11", "Base", "Shared", InstallerSets: [new("Shared", "setup_base.exe"), new("Shared", "base.sh")], DirectoryWide: true),
            new("12", "Expansion", "Shared", "11"),
            new("13", "Bonus Expansion", "Shared", "11"));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        var check = setup.Store.CheckLocalInventory(setup.Settings, default);
        model.SetLocalArchiveCheck(check);

        Assert.Equal(3, model.RegisteredArchiveProducts);
        Assert.Equal(1, model.AffectedArchiveProducts);
        Assert.Equal(2, model.UnassignedInstallerCount);
        Assert.Equal(0, model.ArchiveProblemCount);
        Assert.Contains(check.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.UnassignedDirectory);
        model.SelectedArchiveRow = Assert.Single(model.ArchiveRows, row => row.Product.Id == "11");
        Assert.Equal(2, model.SelectedLocalFindings.Count);
        var multipart = Assert.Single(model.SelectedLocalFindings, row => row.Path.EndsWith(".exe", StringComparison.Ordinal));
        Assert.Equal("Shared/setup_base.exe" + Environment.NewLine + "Shared/setup_base-1.bin", multipart.Files);
        Assert.Contains("New/setup_other-1.bin", Assert.Single(model.UnassignedArchiveFindings, row => row.Path.StartsWith("New/")).Files);
        model.LocalStatusFilter = model.OverviewLocalOptions.Single(option => option.Key == "Attention");
        Assert.Equal("11", Assert.Single(model.ArchiveRows).Product.Id);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task UnreadableOwnedReceiptDoesNotAddAnArchiveWideDuplicate()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], [], signedIn: false);
        root.CreateDirectory("archive", "Game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var receipt = GogArchivePackageReceipt.Prefix + new string('A', 64) + ".json";
        root.CreateFile("archive/Game/" + receipt, "damaged receipt");
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        var check = setup.Store.CheckLocalInventory(setup.Settings, default);
        model.SetLocalArchiveCheck(check);

        Assert.Equal(GogArchiveLocalStatus.Partial, check.Status);
        Assert.NotEmpty(model.SelectedOverviewProduct!.Problems);
        Assert.Equal("Game/" + receipt, Assert.Single(model.SelectedLocalFindings).Path);
        Assert.Equal(1, model.AffectedArchiveProducts);
        Assert.Equal(0, model.ArchiveProblemCount);
        Assert.Equal(0, model.UnassignedInstallerCount);
        Assert.Empty(model.LastSuccessfulLocalCheck);
    }

    [Fact]
    public async Task CurrentOfferAndLocalFindingCanMatchTogetherWithoutCountingParentContext()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11"]);
        root.CreateFile("archive/Orbit/setup_dlc.exe", "game");
        root.CreateFile("archive/Orbit/setup_dlc.sh", "linux");
        api.AddProduct("11", "Orbit", ["12"]);
        api.AddProduct("12", "Expansion", [],
            api.Group("windows", "en", "one", "1.0", api.Part("setup_dlc.exe", "game")),
            api.Group("linux", "de", "two", "2.0", api.Part("setup_dlc.sh", "linux")));
        var setup = await Prepare(root, api, new("11", "Orbit", "Orbit"), new("12", "Expansion", "Orbit", "11"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        var child = model.OverviewProducts.Single(row => row.Id == "12");
        Assert.All(child.Variants, variant => Assert.Equal(GogArchiveUpdateStatus.Unchecked, variant.Status));

        File.Delete(root.GetPath("archive/Orbit/setup_dlc.exe"));
        await model.LoadAssignments.ExecuteAsync(null);
        model.SetLocalArchiveCheck(setup.Store.CheckLocalInventory(setup.Settings, default));
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var comparison = new GogArchiveComparison(GogArchiveComparisonStatus.Complete, api.Inventory.ComparisonAccountGeneration, [],
            [new("12", GogInstallPlatform.Windows, "en", GogArchiveUpdateStatus.Current),
             new("12", GogInstallPlatform.Linux, "de", GogArchiveUpdateStatus.UpdateAvailable)], new(0, 0, 0, 0, 0, TimeSpan.Zero));
        model.SetKnownArchiveUpdates(new(setup.Settings, overview, comparison));
        Assert.Equal(1, model.KnownArchiveUpdates);

        model.TitleSearch = "Expansion";
        model.LocalStatusFilter = model.OverviewLocalOptions.Single(option => option.Key == "Attention");
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == nameof(GogArchiveUpdateStatus.Current));
        model.PlatformFilter = model.OverviewPlatformOptions.Single(option => option.Key == "Linux");
        Assert.Empty(model.ArchiveRows);
        model.PlatformFilter = model.OverviewPlatformOptions.Single(option => option.Key == "Windows");
        model.LanguageFilter = model.OverviewLanguageOptions.Single(option => option.Key == "en");
        model.CleanupFilter = model.OverviewCleanupOptions.Single(option => option.Key == "Candidates");
        Assert.Empty(model.ArchiveRows);
        model.CleanupFilter = model.OverviewCleanupOptions.Single(option => option.Key == null);
        Assert.Equal(1, model.MatchingArchiveProducts);
        Assert.Collection(model.ArchiveRows,
            parent =>
            {
                Assert.True(parent.IsContext);
                Assert.NotEmpty(parent.LocalStatus);
                Assert.Equal("11", parent.Product.Id);
            },
            row =>
            {
                Assert.Equal("12", row.Product.Id);
                Assert.Equal(GogArchiveStrings.Get("Update.Current", "Current"), row.OfferStatus);
                Assert.Equal(GogArchiveStrings.Attention, row.LocalStatus);
            });
        model.ToggleDlcGroup.Execute(model.ArchiveRows[0]);
        Assert.True(Assert.Single(model.ArchiveRows).IsContext);
        Assert.Equal(1, model.MatchingArchiveProducts);
        model.ToggleDlcGroup.Execute(model.ArchiveRows[0]);
        Assert.Equal(2, model.ArchiveRows.Count);
    }

    [Fact]
    public async Task VerifyingOneSelectedSetLeavesTheOtherSetPendingAndInvalidatesTheReport()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Game/setup.exe", "windows");
        root.CreateFile("archive/Game/setup.sh", "linux");
        api.AddProduct("11", "Game", [],
            api.Group("windows", "en", "one", "1.0", api.Part("setup.exe", "windows")),
            api.Group("linux", "en", "two", "1.0", api.Part("setup.sh", "linux")));
        var setup = await Prepare(root, api,
            new GogArchiveAssignment("11", "Game", "Game", InstallerSets: [new("Game", "setup.exe"), new("Game", "setup.sh")]));
        var prompts = new List<string>();
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), message => { prompts.Add(message); return Task.FromResult(true); }, setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SetLocalArchiveCheck(setup.Store.CheckLocalInventory(setup.Settings, default));
        model.SelectedProductFinding = model.SelectedLocalFindings.Single(finding => finding.Path == "Game/setup.sh");
        Assert.True(model.VerifySelectedInstaller.CanExecute(null));
        await model.VerifySelectedInstaller.ExecuteAsync(null);
        Assert.Contains("Game/setup.sh", Assert.Single(prompts));
        Assert.DoesNotContain("setup.exe", prompts[0]);
        Assert.Equal("setup.sh", Assert.Single(Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts).Files).RelativePath);
        Assert.Equal(GogArchiveStrings.Get("Manager.LocalStale", "Local check is out of date. Run it again."), model.LocalArchiveSummary);
        Assert.Empty(model.SelectedLocalFindings);
        model.SetLocalArchiveCheck(setup.Store.CheckLocalInventory(setup.Settings, default));
        Assert.Equal("Game/setup.exe", Assert.Single(model.SelectedLocalFindings).Path);
    }
}
