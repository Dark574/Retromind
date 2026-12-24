using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveIgnoredInventoryTests
{
    [Fact]
    public async Task F28H_HiddenSecondInstallerIsReportedBeforeOpeningLocalImport()
    {
        using var root = new TemporaryDirectory();
        var first = Retromind.Tests.Services.LocalInstall.LocalGameInstallerTests.MakePe(root, "archive/Star Control II/uqm-0.8-win32.exe");
        var second = Retromind.Tests.Services.LocalInstall.LocalGameInstallerTests.MakePe(root, "archive/Wing Commander Saga/darkest-dawn.exe");
        var part = root.CreateFile("archive/Star Control II/uqm-0.8-win32-1.bin", "data");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        await Seed(root, settings, store, [new("Star Control II", [Path.GetFileName(first), Path.GetFileName(part)]),
            new("Wing Commander Saga", [Path.GetFileName(second)])]);
        using var api = new Api([], [], signedIn: false);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(false), store);
        var calls = new List<string[]>();
        vm.ConfigureLocalTransfer(paths => { calls.Add(paths); return Task.CompletedTask; });
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.OpenIgnoredInventory.ExecuteAsync(null);
        vm.SelectAllIgnored.Execute(null);
        // A virtualized/scrolled list can show only one checked row. The filter
        // itself intentionally clears rows it excludes, so keep both in its data source.
        Assert.All(vm.VisibleIgnoredRows, row => Assert.True(row.Marked));
        await vm.TransferIgnoredSelection.ExecuteAsync(null);
        Assert.Empty(calls);
        Assert.Contains("Star Control II/uqm-0.8-win32.exe", vm.IgnoredStatus);
        Assert.Contains("Wing Commander Saga/darkest-dawn.exe", vm.IgnoredStatus);
        Assert.All(vm.VisibleIgnoredRows, row => Assert.True(row.Marked));
        vm.ClearIgnoredSelection.Execute(null);
        vm.IgnoredSearch = "Star Control";
        vm.SelectAllIgnored.Execute(null);
        await vm.TransferIgnoredSelection.ExecuteAsync(null);
        Assert.Equal(new[] { first, part }.Order(), Assert.Single(calls).Order());
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static async Task<GogArchiveManifestSnapshot> Seed(TemporaryDirectory root, DownloadSettings settings,
        GogArchiveManifestStore store, IEnumerable<GogArchiveIgnoredImport> entries, IEnumerable<GogArchiveAssignment>? assignments = null)
    {
        var current = await store.LoadAsync(settings);
        File.WriteAllText(GogArchiveManifestTests.Primary(root), JsonSerializer.Serialize(
            new GogArchiveManifest(GogArchiveManifest.CurrentSchema, current.ArchiveId!, [.. assignments ?? []], [.. entries]), Json));
        return await store.LoadAsync(settings);
    }

    [Fact]
    public async Task EmptyConfirmedInventoryRemainsAccessibleWithZeroEntries()
    {
        using var root = new TemporaryDirectory();
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var manifest = await Seed(root, settings, store, []);
        var result = await store.ReadIgnoredInventoryAsync(settings, manifest, null, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, result.Status);
        Assert.Empty(result.Rows);
        using var api = new Api([], [], signedIn: false);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.Contains("0", vm.IgnoredCounter);
        Assert.True(vm.OpenIgnoredInventory.CanExecute(null));
        await vm.OpenIgnoredInventory.ExecuteAsync(null);
        Assert.Empty(vm.VisibleIgnoredRows);
        Assert.False(vm.ReleaseIgnoredSelection.CanExecute(null));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task InventoryObservesOnlyReferencedPathsAndRetainsAtomicGroups()
    {
        using var root = new TemporaryDirectory();
        var arcanum = root.CreateFile("archive/Arcanum/community_patch.exe", "patch");
        var baldursGate = root.CreateFile("archive/Baldurs Gate/start.sh", "script");
        var spellforce = root.CreateFile("archive/SpellForce/setup_patch.exe", "setup");
        var bin = root.CreateFile("archive/SpellForce/setup_patch-1.bin", "data");
        var closeCombat = root.CreateFile("archive/Close Combat II/setup_close_combat_i.exe", "bonus");
        var xcom = root.CreateFile("archive/X-Com/openxcom.exe", "xcom");
        var xcomAlt = root.CreateFile("archive/X-Com/openxcom-tool.exe", "tool");
        var another = root.CreateFile("archive/Tools/community_patch.exe", "other patch");
        var independent = root.CreateFile("archive/Arcanum/independent.exe", "standalone");
        var main = root.CreateFile("archive/Arcanum/setup_arcanum.exe", "main");
        var linux = root.CreateFile("archive/Baldurs Gate/setup_baldurs_gate.sh", "linux");
        var entries = new GogArchiveIgnoredImport[]
        {
            new("Arcanum", ["community_patch.exe"]), new("Arcanum", ["independent.exe"]),
            new("Baldurs Gate", ["start.sh"]), new("SpellForce", ["setup_patch.exe", "setup_patch-1.bin"]),
            new("Close Combat II", ["setup_close_combat_i.exe"]), new("X-Com", ["openxcom.exe", "openxcom-tool.exe"]),
            new("Tools", ["community_patch.exe"])
        };
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await Seed(root, settings, store, entries,
            [new("11", "Arcanum", "Arcanum", InstallerSets: [new("Arcanum", "setup_arcanum.exe")]),
             new("12", "Baldur's Gate", "Baldurs Gate", InstallerSets: [new("Baldurs Gate", "setup_baldurs_gate.sh")])]);
        using var monitor = new GogArchiveManifestTests.OpenMonitor([arcanum, baldursGate, spellforce, bin, closeCombat,
            xcom, xcomAlt, another, independent, main, linux]);
        var read = await store.ReadIgnoredInventoryAsync(settings, snapshot, null, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, read.Status);
        Assert.Equal(7, read.Rows.Length);
        Assert.Equal(9, read.Rows.Sum(row => row.Parts.Length));
        Assert.All(read.Rows, row => Assert.Equal(GogArchiveIgnoredState.Present, row.State));
        var selected = read.Rows.Where(row => row.Entry.Reference == entries[0].Reference ||
            row.Entry.Reference == entries[3].Reference).ToArray();
        var write = await store.ChangeImportIgnoresAsync(settings, snapshot, selected.Select(row => row.Entry.Reference),
            true, null, default, selected);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, write.Status);
        Assert.False(monitor.HasActivity());
        var restart = await new GogArchiveManifestStore().LoadAsync(settings);
        Assert.Equal(5, restart.IgnoredImports.Length);
        Assert.True(snapshot.Assignments.SequenceEqual(restart.Assignments));
        Assert.Contains(restart.IgnoredImports, entry => entry.Reference == entries[1].Reference);
        Assert.Contains(restart.IgnoredImports, entry => entry.Reference == entries[4].Reference);
        Assert.DoesNotContain(restart.IgnoredImports.SelectMany(entry => entry.Files), name => name == "setup_patch-1.bin");
        Assert.Equal("patch", File.ReadAllText(arcanum));
        Assert.Equal("data", File.ReadAllText(bin));
        Assert.Equal("main", File.ReadAllText(main));
        var previous = await store.ReadPreviousManifestAsync(settings, restart);
        Assert.NotNull(previous);
        var restored = await store.RestoreAsync(settings, restart, previous);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        Assert.Equal(7, restored.Snapshot!.IgnoredImports.Length);
    }

    [Fact]
    public async Task MissingPartialChangedAndUnsafePathsAreDistinguished()
    {
        using var root = new TemporaryDirectory();
        var changed = root.CreateFile("archive/Changes/setup_changed.sh", "old");
        var renamed = root.CreateFile("archive/Changes/setup_renamed.sh", "renamed");
        var moved = root.CreateFile("archive/Changes/setup_moved.sh", "moved");
        root.CreateFile("archive/Changes/setup_set.exe", "exe");
        var linked = root.CreateFile("archive/Changes/setup_linked.exe", "linked");
        var permission = root.CreateFile("archive/Changes/setup_permission.exe", "permission");
        root.CreateDirectory("archive", "Other");
        var settings = GogArchiveManifestTests.Confirm(root);
        var checks = new GogArchiveCheckStore(root.CreateDirectory("state"));
        var store = new GogArchiveManifestStore(checks: checks);
        var entries = new GogArchiveIgnoredImport[]
        {
            new("Changes", ["setup_changed.sh"]), new("Changes", ["setup_renamed.sh"]), new("Changes", ["setup_moved.sh"]),
            new("Changes", ["setup_set.exe", "setup_set-1.bin"]), new("Changes", ["setup_linked.exe"]),
            new("Changes", ["setup_permission.exe"]), new("Other", ["setup_absent.sh"]),
            new("Changes", ["setup_symbolic.sh"]), new("Changes", ["setup_alias.exe"])
        };
        var snapshot = await Seed(root, settings, store, entries);
        var before = store.CheckLocalInventory(settings, default, captureObservation: true);
        Assert.NotNull(before.Observation);
        File.Move(changed, root.GetPath("archive/Other/old.sh"));
        File.WriteAllText(changed, "new");
        File.Move(renamed, renamed + ".old");
        File.Move(moved, root.GetPath("archive/Other/setup_moved.sh"));
        GogArchiveManifestTests.MountCommand("ln", linked, root.GetPath("archive/Changes/setup_alias.exe"));
        File.CreateSymbolicLink(root.GetPath("archive/Changes/setup_symbolic.sh"), changed);
        var originalMode = File.GetUnixFileMode(permission);
        File.SetUnixFileMode(permission, UnixFileMode.None);
        try
        {
            var inventory = await store.ReadIgnoredInventoryAsync(settings, snapshot, before.Observation, default);
            var byName = inventory.Rows.ToDictionary(row => row.Entry.Reference.FileName);
            Assert.Equal(GogArchiveIgnoredState.Changed, byName["setup_changed.sh"].State);
            Assert.Equal(GogArchiveIgnoredState.Missing, byName["setup_renamed.sh"].State);
            Assert.Equal(GogArchiveIgnoredState.Missing, byName["setup_moved.sh"].State);
            Assert.Equal(GogArchiveIgnoredState.Partial, byName["setup_set.exe"].State);
            Assert.Equal(GogArchiveIgnoredState.Missing, byName["setup_absent.sh"].State);
            Assert.Equal(GogArchiveIgnoredProblem.Permission, Assert.Single(byName["setup_permission.exe"].Parts).Problem);
            Assert.Equal(GogArchiveIgnoredProblem.Unsafe, Assert.Single(byName["setup_symbolic.sh"].Parts).Problem);
            var hardlink = Assert.Single(byName["setup_linked.exe"].Parts);
            var alias = Assert.Single(byName["setup_alias.exe"].Parts);
            Assert.Equal(GogArchiveIgnoredProblem.Hardlink, hardlink.Problem);
            Assert.Equal(hardlink.Stamp, alias.Stamp);
            Assert.Equal(2u, alias.Links);
            Assert.False(byName["setup_permission.exe"].HasMissing);
            Assert.False(byName["setup_symbolic.sh"].HasMissing);
            using var api = new Api([], [], signedIn: false);
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
                () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
            await vm.LoadAssignments.ExecuteAsync(null);
            await vm.OpenIgnoredInventory.ExecuteAsync(null);
            vm.MissingIgnoresOnly = true;
            Assert.Equal(4, vm.VisibleIgnoredRows.Count);
            vm.MissingIgnoresOnly = false;
            vm.IgnoredSearch = "setup_alias.exe";
            Assert.Single(vm.VisibleIgnoredRows);
        }
        finally { File.SetUnixFileMode(permission, originalMode); }
    }

    [Fact]
    public async Task ConfirmedBindingTakesPrecedenceAndConcurrentWriteCannotRemoveAnotherEntry()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("archive/Game/setup_game.sh", "registered");
        root.CreateFile("archive/Game/patch.exe", "patch");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await Seed(root, settings, store, [new("Game", ["setup_game.sh"]), new("Game", ["patch.exe"])],
            [new("11", "Game display title", "Game", InstallerSets: [new("Game", "setup_game.sh")])]);
        var inventory = await store.ReadIgnoredInventoryAsync(settings, snapshot, null, default);
        var registeredRow = inventory.Rows.Single(row => row.Entry.Reference.FileName == "setup_game.sh");
        Assert.Equal(GogArchiveIgnoredState.Conflict, registeredRow.State);
        Assert.Equal("Game display title", registeredRow.ProductTitle);
        using var api = new Api([], [], signedIn: false);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
        await model.LoadAssignments.ExecuteAsync(null);
        await model.OpenIgnoredInventory.ExecuteAsync(null);
        model.IgnoredSearch = "display title";
        Assert.Single(model.VisibleIgnoredRows);
        var patch = inventory.Rows.Single(row => row.Entry.Reference.FileName == "patch.exe");
        var first = await store.ChangeImportIgnoresAsync(settings, snapshot, [patch.Entry.Reference], true, null, default, [patch]);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, first.Status);
        var conflict = inventory.Rows.Single(row => row.Conflict);
        var second = await store.ChangeImportIgnoresAsync(settings, snapshot, [conflict.Entry.Reference], true, null, default, [conflict]);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, second.Status);
        Assert.True(snapshot.Assignments.SequenceEqual(first.Snapshot!.Assignments));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmationCannotRemoveEntryIfFileChangesOrAppears(bool missingInitially)
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var path = root.GetPath("archive/Game/setup_game.sh");
        if (!missingInitially) File.WriteAllText(path, "old");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await Seed(root, settings, store, [new("Game", ["setup_game.sh"])]);
        var row = Assert.Single((await store.ReadIgnoredInventoryAsync(settings, snapshot, null, default)).Rows);
        File.WriteAllText(path, "changed");
        var result = await store.ChangeImportIgnoresAsync(settings, snapshot, [row.Entry.Reference], true, null, default, [row]);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, result.Status);
        Assert.Single((await store.LoadAsync(settings)).IgnoredImports);
    }

    [Fact]
    public async Task ScopedDirectIgnoreUsesLocalImportGroupingAndRejectsRegisteredOrActiveSource()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("archive/Game/setup_game.sh", "base");
        var exe = root.CreateFile("archive/Game/setup_patch.exe", "patch");
        var part = root.CreateFile("archive/Game/setup_patch-1.bin", "part");
        root.CreateFile("archive/Unrelated/setup_unrelated.sh", "other");
        var settings = GogArchiveManifestTests.Confirm(root);
        var inUse = false;
        var store = new GogArchiveManifestStore(installerDirectoryInUse: (_, _) => inUse);
        var snapshot = await Seed(root, settings, store, [], [new("11", "Game", "Game", InstallerSets: [new("Game", "setup_game.sh")])]);
        using var api = new Api([], [], signedIn: false);
        var reference = new GogArchiveInstallerReference("Game", "setup_patch.exe");
        var preview = await api.Inventory.PreviewImportAsync(store, settings, localIgnore: reference);
        var row = Assert.Single(preview.Rows);
        Assert.True(GogArchiveManifestStore.CanIgnoreImportRow(row));
        Assert.Equal(2, row.Installer!.Files.Count);
        Assert.DoesNotContain("Unrelated", preview.Directories.Keys);
        Assert.Empty(api.RequestPaths);
        inUse = true;
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked,
            (await store.ChangeImportIgnoresAsync(settings, snapshot, [reference], false, preview, default)).Status);
        inUse = false;
        File.Move(part, part + ".old");
        File.WriteAllText(part, "new");
        Assert.Equal(GogArchiveManifestWriteStatus.Stale,
            (await store.ChangeImportIgnoresAsync(settings, snapshot, [reference], false, preview, default)).Status);
        preview = await api.Inventory.PreviewImportAsync(store, settings, localIgnore: reference);
        using var monitor = new GogArchiveManifestTests.OpenMonitor([exe, part]);
        var result = await store.ChangeImportIgnoresAsync(settings, snapshot, [reference], false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
        Assert.False(monitor.HasActivity());
        var registeredReference = new GogArchiveInstallerReference("Game", "setup_game.sh");
        var registered = await api.Inventory.PreviewImportAsync(store, settings, localIgnore: registeredReference);
        Assert.False(GogArchiveManifestStore.CanIgnoreImportRow(Assert.Single(registered.Rows)));
        Assert.True(snapshot.Assignments.SequenceEqual(result.Snapshot!.Assignments));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task HistoricalIgnoreConflictingWithReceiptCanBeReleasedWithoutChangingReceiptOrConsent()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string file = "setup_recorded_1.2_(1234).exe";
        root.CreateFile("archive/Recorded/" + file, "official");
        api.AddProduct("11", "Recorded", [], api.Group("windows", "en", "en1", "1", api.Part(file, "official")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Recorded", "Recorded"));
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api, setup));
        var receiptPath = Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));
        var receiptBefore = File.ReadAllBytes(receiptPath);
        var snapshot = await setup.Store.LoadAsync(setup.Settings);
        File.WriteAllText(GogArchiveManifestTests.Primary(root), JsonSerializer.Serialize(
            snapshot.Document! with { IgnoredImports = [new("Recorded", [file])] }, Json));
        snapshot = await setup.Store.LoadAsync(setup.Settings);
        var result = await setup.Store.ReadIgnoredInventoryAsync(setup.Settings, snapshot, null, default);
        var row = Assert.Single(result.Rows);
        Assert.True(row.Conflict);
        Assert.Equal(GogArchiveIgnoredState.Conflict, row.State);
        var write = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, snapshot, [row.Entry.Reference],
            true, null, default, [row]);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, write.Status);
        Assert.Equal(receiptBefore, File.ReadAllBytes(receiptPath));
        Assert.True(snapshot.Assignments.SequenceEqual(write.Snapshot!.Assignments));
        Assert.Equal(receipt.GenerationId, Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts).GenerationId);
    }

    [Fact]
    public async Task ScopedDirectIgnoreKeepsDirectoryOnlyRegistration()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("archive/Game/setup_game_1.2_(1234).exe", "registered");
        root.CreateFile("archive/Game/helper.exe", "extra");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await Seed(root, settings, store, [], [new("11", "Game", "Game")]);
        using var api = new Api([], [], signedIn: false);
        var primary = await api.Inventory.PreviewImportAsync(store, settings,
            localIgnore: new("Game", "setup_game_1.2_(1234).exe"));
        Assert.False(GogArchiveManifestStore.CanIgnoreImportRow(Assert.Single(primary.Rows)));
        var helper = await api.Inventory.PreviewImportAsync(store, settings, localIgnore: new("Game", "helper.exe"));
        Assert.True(GogArchiveManifestStore.CanIgnoreImportRow(Assert.Single(helper.Rows)));
        Assert.True(snapshot.Assignments.SequenceEqual((await store.LoadAsync(settings)).Assignments));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task UnreadableDirectoryIsNeverClassifiedAsMissing()
    {
        using var root = new TemporaryDirectory();
        var directory = root.CreateDirectory("archive", "Restricted");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await Seed(root, settings, store, [new("Restricted", ["setup_missing.exe"])]);
        var old = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.None);
        try
        {
            var row = Assert.Single((await store.ReadIgnoredInventoryAsync(settings, snapshot, null, default)).Rows);
            Assert.Equal(GogArchiveIgnoredState.Unknown, row.State);
            Assert.False(row.HasMissing);
            Assert.Equal(GogArchiveIgnoredProblem.Permission, Assert.Single(row.Parts).Problem);
        }
        finally { File.SetUnixFileMode(directory, old); }
    }

    [Fact]
    public async Task FailedWritePreservesPrimaryAndFiles()
    {
        using var root = new TemporaryDirectory();
        var path = root.CreateFile("archive/Game/setup_game.sh", "payload");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await Seed(root, settings, store, [new("Game", ["setup_game.sh"])]);
        var row = Assert.Single((await store.ReadIgnoredInventoryAsync(settings, snapshot, null, default)).Rows);
        var failing = new GogArchiveManifestStore((checkpoint, target) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.BeforeRename && target == GogArchiveManifest.FileName) throw new IOException("Synthetic failure");
        });
        var result = await failing.ChangeImportIgnoresAsync(settings, snapshot, [row.Entry.Reference], true, null, default, [row]);
        Assert.NotEqual(GogArchiveManifestWriteStatus.Saved, result.Status);
        Assert.Single((await store.LoadAsync(settings)).IgnoredImports);
        Assert.Equal("payload", File.ReadAllText(path));
    }

    [Fact]
    public async Task FilteredMultiSelectionConfirmationAndNavigationPreserveContext()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("archive/Game/setup_main.sh", "main");
        root.CreateFile("archive/Game/setup_patch.exe", "patch");
        root.CreateFile("archive/Game/setup_patch-1.bin", "part");
        root.CreateFile("archive/Other/setup_patch.exe", "patch");
        root.CreateFile("archive/Other/bonus.sh", "bonus");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        await Seed(root, settings, store, [new("Game", ["setup_patch.exe", "setup_patch-1.bin"]),
            new("Other", ["setup_patch.exe"]), new("Other", ["bonus.sh"])],
            [new("11", "Game", "Game", InstallerSets: [new("Game", "setup_main.sh")])]);
        using var api = new Api([], [], signedIn: false);
        var confirm = false;
        var prompted = 0;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings, () => Task.FromResult<string?>(null),
            _ => { prompted++; return Task.FromResult(confirm); }, store);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.TitleSearch = "Game";
        var product = Assert.Single(vm.GameArchiveRows);
        vm.SelectedGameArchiveRow = product;
        await vm.OpenIgnoredInventory.ExecuteAsync(null);
        vm.SelectAllIgnored.Execute(null);
        vm.IgnoredSearch = ".exe";
        Assert.Equal(2, vm.VisibleIgnoredRows.Count);
        Assert.All(vm.VisibleIgnoredRows, row => Assert.True(row.Marked));
        await vm.ReleaseIgnoredSelection.ExecuteAsync(null);
        Assert.Equal(1, prompted);
        Assert.Equal(3, (await store.LoadAsync(settings)).IgnoredImports.Length);
        confirm = true;
        await vm.ReleaseIgnoredSelection.ExecuteAsync(null);
        Assert.Equal(2, prompted);
        Assert.Empty(vm.VisibleIgnoredRows);
        Assert.False(vm.ReleaseIgnoredSelection.CanExecute(null));
        Assert.Contains("1", vm.IgnoredCounter);
        vm.IgnoredSearch = "";
        Assert.Single(vm.VisibleIgnoredRows);
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)vm.BackToArchive).ExecuteAsync(null);
        Assert.Equal("Game", vm.TitleSearch);
        Assert.Equal(product.Key, vm.SelectedGameArchiveRow!.Key);
        Assert.Single((await store.LoadAsync(settings)).IgnoredImports);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task DirectFindingAndNewPageUpdateExistingImportReviewAndLocalDisplay()
    {
        using var root = new TemporaryDirectory();
        var patch = root.CreateFile("archive/Direct/setup_patch.exe", "patch");
        root.CreateFile("archive/Other/setup_other.sh", "other");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        await Seed(root, settings, store, []);
        using var api = new Api([], [], signedIn: false);
        var prompts = 0;
        string? opened = null;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => { prompts++; return Task.FromResult(true); }, store,
            openFolder: (folder, _) => { opened = folder; return Task.FromResult(true); });
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.SelectedArchiveTab = 2;
        await vm.FindImportSuggestions.ExecuteAsync(null);
        Assert.Contains(vm.ImportRows, row => row.LocalFileName == "setup_patch.exe");
        var requests = api.RequestPaths.ToArray();
        vm.SelectedArchiveTab = 0;
        vm.SetLocalArchiveCheck(store.CheckLocalInventory(settings, default, captureObservation: true));
        vm.SelectedArchiveFinding = vm.UnassignedArchiveFindings.Single(row => row.Path == "Direct/setup_patch.exe");
        Assert.True(vm.IgnoreArchiveFinding.CanExecute(null));
        await vm.IgnoreArchiveFinding.ExecuteAsync(null);
        Assert.Equal(1, prompts);
        Assert.DoesNotContain(vm.UnassignedArchiveFindings, row => row.Path == "Direct/setup_patch.exe");
        Assert.DoesNotContain(vm.ArchiveProblems, row => row.Path == "Direct");
        Assert.Contains(vm.UnassignedArchiveFindings, row => row.Path == "Other/setup_other.sh");
        vm.ShowIgnoredImportRows = true;
        Assert.True(vm.ImportRows.Single(row => row.LocalFileName == "setup_patch.exe").IsIgnored);
        await vm.OpenIgnoredInventory.ExecuteAsync(null);
        Assert.Single(vm.VisibleIgnoredRows);
        vm.SelectAllIgnored.Execute(null);
        await vm.OpenIgnoredFolder.ExecuteAsync(null);
        Assert.Equal(Path.GetDirectoryName(patch), opened);
        await vm.ReleaseIgnoredSelection.ExecuteAsync(null);
        Assert.Equal(2, prompts);
        Assert.Empty(vm.VisibleIgnoredRows);
        Assert.False(vm.ImportRows.Single(row => row.LocalFileName == "setup_patch.exe").IsIgnored);
        Assert.Equal(requests, api.RequestPaths);
        Assert.Equal("patch", File.ReadAllText(patch));
    }

    [Fact]
    public async Task PrivateMount_IgnoredInventoryDistinguishesUnavailableAndChangedArchiveFromMissingPaths()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var portal = root.CreateDirectory("archive");
        var original = root.CreateDirectory("original");
        var foreign = root.CreateDirectory("foreign");
        Directory.CreateDirectory(Path.Combine(original, "Game"));
        var store = new GogArchiveManifestStore();
        DownloadSettings settings;
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, portal);
        try
        {
            settings = GogArchiveManifestTests.Confirm(root);
            var snapshot = await Seed(root, settings, store, [new("Game", ["setup_missing.sh"])]);
            Assert.Equal(GogArchiveIgnoredState.Missing, Assert.Single(
                (await store.ReadIgnoredInventoryAsync(settings, snapshot, null, default)).Rows).State);
            GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, Path.Combine(portal, "Game"));
            try
            {
                var nested = Assert.Single((await store.ReadIgnoredInventoryAsync(settings, snapshot, null, default)).Rows);
                Assert.False(nested.HasMissing);
                Assert.Equal(GogArchiveIgnoredState.Unknown, nested.State);
            }
            finally { GogArchiveManifestTests.MountCommand("umount", Path.Combine(portal, "Game")); }
        }
        finally { GogArchiveManifestTests.MountCommand("umount", portal); }
        var absent = await store.ReadIgnoredInventoryAsync(settings, null, null, default);
        Assert.Empty(absent.Rows);
        Assert.Equal(GogArchiveManifestStatus.VolumeMissing, absent.Manifest!.Status);
        GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, portal);
        try
        {
            var different = await store.ReadIgnoredInventoryAsync(settings, null, null, default);
            Assert.Empty(different.Rows);
            Assert.Equal(GogArchiveManifestStatus.VolumeDifferent, different.Manifest!.Status);
        }
        finally { GogArchiveManifestTests.MountCommand("umount", portal); }
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, portal);
        try { Assert.Single((await store.ReadIgnoredInventoryAsync(settings, null, null, default)).Rows); }
        finally { GogArchiveManifestTests.MountCommand("umount", portal); }
    }
}
