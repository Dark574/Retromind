using System.Text.Json.Nodes;
using Avalonia.Threading;
using Retromind.Resources;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F16a_RemovedPredecessorAndHistoricalCandidatesDoNotInvalidateTheReplacement(bool automatic)
    {
        using var f = new Fixture(recordChecks: true, enableCleanup: automatic);
        using var api = new Api([], [], signedIn: false, checkStore: f.Checks);
        var old = await f.Publish("1449651388", "1.3.0.8", "old", installerFileName: "setup_grim_dawn_1.3.0.8.exe", binParts: 2);
        var snapshot = await f.Store.LoadAsync(f.Settings);
        f.Root.CreateFile($"Archive/{old.SourceDirectory}/dlc.sh", "unproved DLC");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings, snapshot,
            new("1536648751", "Grim Dawn DLC", old.Assignment.RelativePath, old.Assignment.ProductId,
                [new(old.SourceDirectory, "dlc.sh")]))).Status);
        var full = f.Store.CheckLocalInventory(f.Settings, default, captureObservation: true);
        f.Checks.RecordLocal(full);
        var replacement = await f.Publish("1449651388", "1.3.1.2", "new", [old],
            installerFileName: "setup_grim_dawn_1.3.1.2.exe", binParts: 2);
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(f, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            Assert.Equal(LocalText(GameArchiveLocalState.Ok), vm.SelectedProductLocal);
            if (automatic)
            {
                Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings,
                    [Completion(f.Settings, replacement, old)], () => true));
                vm.RefreshCleanupResults(GogArchiveCleanupRun.Finished);
            }
            else
            {
                Assert.Equal(ArchiveRemovalBlock.None, await Delete(f, old));
                vm.ArchiveMetadataChanged();
            }
            Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
            using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, replacement));
            await DrainArchiveLoads(vm);
            Assert.Equal(LocalText(GameArchiveLocalState.Ok), vm.SelectedProductLocal);
            Assert.Single(vm.SelectedInstallerSets);
            Assert.Equal(replacement.GenerationId, vm.SelectedOverviewGeneration?.Key);
            Assert.Empty(vm.LocalCheckNotice);
            Assert.False(opens.HasActivity());
        });

        // The F1.6 profile from a scoped refresh may still contain previously observed,
        // now intentionally removed candidates. Read exactly that obsolete JSON shape.
        var local = Directory.GetFiles(f.Root.GetPath("State", "GogArchiveChecks"), "local.json", SearchOption.AllDirectories).Single();
        var json = JsonNode.Parse(File.ReadAllText(local))!;
        var directory = json["data"]!["observation"]!["directories"]![replacement.SourceDirectory]!;
        directory["unconfirmedExternalChanges"] = true;
        directory["unconfirmedCandidates"] = new JsonArray(old.Files.Select(part => (JsonNode?)JsonValue.Create(part.RelativePath)).ToArray());
        File.WriteAllText(local, json.ToJsonString());
        var target = GogArchiveTarget.Capture(f.Settings);
        var history = await f.Checks.ReadAsync(target, default);
        Assert.Equal(full.CheckedAt, history.Local!.CompletedAt);
        using var reopened = CreateRefreshModel(f, api);
        await reopened.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(LocalText(GameArchiveLocalState.Ok), reopened.SelectedProductLocal);
        Assert.Empty(reopened.LocalCheckNotice);
        reopened.LocalStatusFilter = reopened.OverviewLocalOptions.Single(filter => filter.Key == "Problem");
        Assert.Equal("1536648751", Assert.Single(reopened.GameArchiveRows, row => !row.Context).Key.Id);
        reopened.LocalStatusFilter = null;
        reopened.SelectedGameArchiveRow = reopened.GameArchiveRows.Single(row => row.Key.Id == old.Assignment.ProductId);
        await reopened.CheckInstallerIntegrity.ExecuteAsync(null);
        Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"), reopened.SelectedContentStatus);
        Assert.Equal(LocalText(GameArchiveLocalState.Ok), reopened.SelectedProductLocal);
        Assert.Equal(full.CheckedAt, (await f.Checks.ReadAsync(target, default)).Local!.CompletedAt);
        Assert.Empty(api.RequestPaths);
    }

    [Theory]
    [InlineData("missing", "Incomplete")]
    [InlineData("changed", "Problem")]
    [InlineData("damaged", "Problem")]
    [InlineData("unproven", "Problem")]
    public async Task F16a_CurrentEvidenceAndFiltersPreserveRealProblemsAcrossPlatforms(string change, string expectedState)
    {
        var expected = Enum.Parse<GameArchiveLocalState>(expectedState);
        using var f = new Fixture(recordChecks: true, enableCleanup: false);
        using var api = new Api([], [], signedIn: false, checkStore: f.Checks);
        var windows = await f.Publish("11", "1", "windows", installerFileName: "setup_win.exe", binParts: 2);
        var linux = await f.Publish("11", "1", "linux", platform: GogInstallPlatform.Linux, installerFileName: "setup_linux.sh");
        var complete = f.Store.CheckLocalInventory(f.Settings, default, captureObservation: true);
        f.Checks.RecordLocal(complete);
        var missingPart = PartPaths(f, windows).Single(path => path.EndsWith("-2.bin", StringComparison.Ordinal));
        switch (change)
        {
            case "missing": File.Delete(missingPart); break;
            case "changed": File.AppendAllText(missingPart, "changed"); break;
            case "damaged":
                File.WriteAllText(f.PartPath(linux), "LINUX");
                var integrity = await f.Store.CheckGenerationIntegrityAsync(f.Settings, linux, null, default);
                await f.Checks.RecordContentAsync(GogArchiveTarget.Capture(f.Settings), integrity.CheckBinding!, integrity.Observations);
                break;
            case "unproven":
                var snapshot = await f.Store.LoadAsync(f.Settings);
                var assignment = Assert.Single(snapshot.Assignments);
                f.Root.CreateFile($"Archive/{assignment.RelativePath}/unproven.sh", "unproven");
                Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings, snapshot,
                    assignment with { InstallerSets = [.. assignment.BoundInstallers, new(assignment.RelativePath, "unproven.sh")] })).Status);
                break;
        }
        using var vm = CreateRefreshModel(f, api);
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(LocalText(expected), Assert.Single(vm.GameArchiveRows).Local);
        if (change == "missing")
            Assert.Contains(vm.SelectedLocalFindings, row => row.Path.EndsWith("-2.bin", StringComparison.Ordinal));
        vm.LocalStatusFilter = vm.OverviewLocalOptions.Single(filter => filter.Key == expected.ToString());
        Assert.Single(vm.GameArchiveRows);
        vm.StatusFilter = vm.OverviewStatusOptions.Single(filter => filter.Key == nameof(GogArchiveUpdateStatus.Unchecked));
        Assert.Single(vm.GameArchiveRows);
        vm.StatusFilter = vm.OverviewStatusOptions.Single(filter => filter.Key == nameof(GogArchiveUpdateStatus.Current));
        Assert.Empty(vm.GameArchiveRows);
        vm.StatusFilter = null;
        vm.PlatformFilter = vm.OverviewPlatformOptions.Single(filter => filter.Key == nameof(GogInstallPlatform.Linux));
        Assert.Equal(LocalText(expected), Assert.Single(vm.GameArchiveRows).Local);
        vm.LocalStatusFilter = vm.OverviewLocalOptions.Single(filter => filter.Key == nameof(GameArchiveLocalState.Ok));
        Assert.Empty(vm.GameArchiveRows);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task F16a_UnavailableAndUncheckedAreSeparateFromOkAndHistory()
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api([], [], signedIn: false, checkStore: f.Checks);
        var receipt = await f.Publish("11", "1", "complete", platform: GogInstallPlatform.Linux);
        var folder = f.Root.CreateDirectory("Archive", "Unproved");
        var manifest = await f.Store.LoadAsync(f.Settings);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings, manifest,
            new("22", "Unproved", Path.GetFileName(folder)))).Status);
        using var vm = CreateRefreshModel(f, api);
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(LocalText(GameArchiveLocalState.Ok), vm.GameArchiveRows.Single(row => row.Key.Id == "11").Local);
        Assert.Equal(LocalText(GameArchiveLocalState.Unchecked), vm.GameArchiveRows.Single(row => row.Key.Id == "22").Local);
        Assert.Equal(6, vm.OverviewLocalOptions.Count);
        vm.LocalStatusFilter = vm.OverviewLocalOptions.Single(filter => filter.Key == nameof(GameArchiveLocalState.Unchecked));
        Assert.Equal("22", Assert.Single(vm.GameArchiveRows).Key.Id);
        vm.LocalStatusFilter = null;
        Directory.Move(f.Archive, f.Archive + "-detached");
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.All(vm.GameArchiveRows, row => Assert.Equal(LocalText(GameArchiveLocalState.Unavailable), row.Local));
        vm.LocalStatusFilter = vm.OverviewLocalOptions.Single(filter => filter.Key == nameof(GameArchiveLocalState.Unavailable));
        Assert.Equal(2, vm.GameArchiveRows.Count);
        vm.StatusFilter = vm.OverviewStatusOptions.Single(filter => filter.Key == nameof(GogArchiveUpdateStatus.Current));
        Assert.Empty(vm.GameArchiveRows);
        vm.StatusFilter = vm.OverviewStatusOptions.Single(filter => filter.Key == nameof(GogArchiveUpdateStatus.Unchecked));
        Assert.Equal(2, vm.GameArchiveRows.Count);
        vm.StatusFilter = null;
        Directory.Move(f.Archive + "-detached", f.Archive);
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.Empty(vm.GameArchiveRows);
        vm.LocalStatusFilter = null;
        Assert.Equal(LocalText(GameArchiveLocalState.Ok), vm.GameArchiveRows.Single(row => row.Key.Id == "11").Local);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task F16a_MissingAssignmentDirectoryIsAConcreteProblem()
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api([], [], signedIn: false, checkStore: f.Checks);
        var folder = f.Root.CreateDirectory("Archive", "Missing folder");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings,
            await f.Store.LoadAsync(f.Settings), new("11", "Missing folder", Path.GetFileName(folder)))).Status);
        Directory.Delete(folder);
        using var vm = CreateRefreshModel(f, api);
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(LocalText(GameArchiveLocalState.Problem), vm.SelectedProductLocal);
        Assert.NotEmpty(vm.SelectedActionNotice);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task F16a_LateFullCheckCannotRestoreFindingsSupersededByPublication()
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api([], [], signedIn: false, checkStore: f.Checks);
        var path = f.Root.CreateFile("Archive/Manual/setup.sh", "original");
        var assignment = new GogArchiveAssignment("11", "Manual", "Manual", InstallerSets: [new("Manual", "setup.sh")]);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings,
            await f.Store.LoadAsync(f.Settings), assignment)).Status);
        var older = f.Store.CheckLocalInventory(f.Settings, default, captureObservation: true);
        Assert.Contains(older.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate);
        var adopted = await f.AdoptInPlace(version: "1", folder: "Manual", title: "Manual", explicitBinding: true);
        var target = GogArchiveTarget.Capture(f.Settings);
        f.Checks.RecordLocal(older);
        var history = (await f.Checks.ReadAsync(target, default)).Local!;
        Assert.Equal(older.CheckedAt, history.CompletedAt);
        Assert.Empty(history.Observation!.Findings);
        using var monitor = new GogArchiveManifestTests.OpenMonitor([path]);
        using var vm = CreateRefreshModel(f, api);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.SetLocalArchiveCheck(older);
        Assert.Equal(LocalText(GameArchiveLocalState.Ok), vm.SelectedProductLocal);
        Assert.Equal(adopted.GenerationId, vm.SelectedOverviewGeneration?.Key);
        Assert.False(monitor.HasActivity());
        Assert.Empty(api.RequestPaths);
    }

    private static string LocalText(GameArchiveLocalState state) => GogArchiveInventoryViewModel.LocalStatusText(state);
}
