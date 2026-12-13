using System.Text.Json.Nodes;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveImportIgnoreTests
{
    [Fact]
    public async Task ResumedVerificationExcludesIgnoredMultipartInstallerInAssignedDirectory()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string exe = "setup_known_game_1.2_(1234).exe";
        const string part = "setup_known_game_1.2_(1234)-1.bin";
        var files = new[] { root.CreateFile($"archive/Game/{exe}", "original"),
            root.CreateFile($"archive/Game/{part}", "part") };
        api.AddProduct("11", "Known Game", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var reference = Assert.Single(preview.Rows).Installer!.Reference;
        var ignored = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest, [reference], false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, ignored.Status);
        await GogArchiveManifestTests.Save(setup.Store, setup.Settings, ignored.Snapshot!, new("11", "Known Game", "Game"));

        using var restarted = new Api(["11"], ["11"]);
        restarted.AddProduct("11", "Known Game", [], restarted.Group("windows", "en", "current", "1.2",
            restarted.Part(exe, "original"), restarted.Part(part, "part")));
        await restarted.SignInAsync();
        var store = new GogArchiveManifestStore();
        var manifest = await store.LoadAsync(setup.Settings);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(files);
        var pending = await restarted.Inventory.FindPendingVerificationAsync(store, setup.Settings, manifest, null, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, pending.Status);
        Assert.Empty(pending.Sets);
        Assert.Empty(restarted.RequestPaths);
        Assert.False(monitor.HasActivity());

        // A selection prepared before the ignore entry was saved must also be filtered.
        var oldSelection = new GogArchiveInstallerReference?[] { reference }.ToLookup(_ => "11");
        var skipped = await restarted.Inventory.AdoptAsync(store, setup.Settings, manifest, null,
            importProducts: new HashSet<string> { "11" }, importInstallers: oldSelection, unchanged: []);
        Assert.Empty(skipped.Items);
        Assert.Empty(restarted.RequestPaths);
        Assert.Equal(0, skipped.Metrics!.BytesRead);
        var oldFolderSelection = new GogArchiveInstallerReference?[] { null }.ToLookup(_ => "11");
        var skippedFolder = await restarted.Inventory.AdoptAsync(store, setup.Settings, manifest, null,
            importProducts: new HashSet<string> { "11" }, importInstallers: oldFolderSelection);
        Assert.Empty(skippedFolder.Items);
        Assert.Empty(restarted.RequestPaths);
        Assert.Equal(0, skippedFolder.Metrics!.BytesRead);
        Assert.False(monitor.HasActivity());
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));

        var restored = await store.ChangeImportIgnoresAsync(setup.Settings, manifest, [reference], true, null, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        var next = await restarted.Inventory.FindPendingVerificationAsync(store, setup.Settings, restored.Snapshot!, null, default);
        Assert.Equal(reference, Assert.Single(next.Sets));
        var adopted = await restarted.Inventory.AdoptAsync(store, setup.Settings, restored.Snapshot!, null,
            importProducts: new HashSet<string> { "11" }, importInstallers: next.Installers, unchanged: next.Unchanged);
        Assert.Equal(new[] { exe, part }, GogArchiveAdoptionTests.Saved(adopted).Files.Select(file => file.RelativePath));
        Assert.Contains("/products/11", restarted.RequestPaths);
        Assert.Equal(2, adopted.Metrics!.InstallerOpens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IgnoredVariantAndDlcDoNotPreventVerificationOfAnotherInstallerInTheSameDirectory(bool sameSize)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11"]);
        const string main = "setup_known_game_1.2_(1234).exe";
        const string ignoredVariant = "setup_known_game_de_1.2_(1234).exe";
        const string ignoredPart = "setup_known_game_de_1.2_(1234)-1.bin";
        const string ignoredDlc = "setup_known_game_expansion_1.3_(5678).exe";
        const string mainPayload = "current permitted main";
        var variantPayload = sameSize ? new string('x', mainPayload.Length) : "German";
        root.CreateFile($"archive/Game/{main}", mainPayload);
        var ignoredFiles = new[] { root.CreateFile($"archive/Game/{ignoredVariant}", variantPayload),
            root.CreateFile($"archive/Game/{ignoredPart}", "German part"),
            root.CreateFile($"archive/Game/{ignoredDlc}", "DLC") };
        api.AddProduct("11", "Known Game", ["12"],
            api.Group("windows", "en", "en", "1.2", api.Part(main, mainPayload)),
            api.Group("windows", "de", "de", "1.2", api.Part(ignoredVariant, variantPayload), api.Part(ignoredPart, "German part")));
        api.AddProduct("12", "Known Game Expansion", [],
            api.Group("windows", "en", "dlc", "1.3", api.Part(ignoredDlc, "DLC")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var excluded = preview.Rows.Where(row => row.Installer?.Reference.FileName is ignoredVariant or ignoredDlc)
            .Select(row => row.Installer!.Reference).ToArray();
        Assert.Equal(2, excluded.Length);
        var ignored = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest, excluded, false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, ignored.Status);
        GogArchiveInstallerReference allowed = new("Game", main);
        var baseGame = await GogArchiveManifestTests.Save(setup.Store, setup.Settings, ignored.Snapshot!,
            new("11", "Known Game", "Game", InstallerSets: [allowed], DirectoryWide: true));
        var manifest = await GogArchiveManifestTests.Save(setup.Store, setup.Settings, baseGame,
            new("12", "Known Game Expansion", "Game", "11"));
        var requestsBefore = api.RequestPaths.Count;
        using var monitor = new GogArchiveManifestTests.OpenMonitor(ignoredFiles);
        var pending = await api.Inventory.FindPendingVerificationAsync(setup.Store, setup.Settings, manifest, null, default);
        Assert.Equal(allowed, Assert.Single(pending.Sets));
        Assert.False(pending.Installers.Contains("12"));

        var oldSelection = new (string Product, GogArchiveInstallerReference? Reference)[]
        {
            ("11", allowed), ("11", new("Game", ignoredVariant)), ("12", new("Game", ignoredDlc))
        }.ToLookup(item => item.Product, item => item.Reference, StringComparer.Ordinal);
        var result = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, manifest, null,
            importProducts: new HashSet<string> { "11", "12" }, importInstallers: oldSelection, unchanged: pending.Unchanged);
        var receipt = GogArchiveAdoptionTests.Saved(result);
        Assert.Equal("11", receipt.Assignment.ProductId);
        Assert.Equal(main, Assert.Single(receipt.Files).RelativePath);
        Assert.Single(result.Items);
        Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));
        var requests = api.RequestPaths.Skip(requestsBefore).ToArray();
        // Equal sizes need the downlink filenames to distinguish the offers. Their checksums
        // are unnecessary once the filenames show that the second variant is excluded.
        Assert.Equal(sameSize
                ? new[] { "/products/11", "/downlink/1", "/checksum/1", "/downlink/2", "/downlink/3" }
                : new[] { "/products/11", "/downlink/1", "/checksum/1" },
            requests.Where(path => path.StartsWith("/products/") || path.StartsWith("/downlink/") || path.StartsWith("/checksum/")));
        Assert.False(monitor.HasActivity());
        Assert.Equal(1, result.Metrics!.InstallerOpens);
        Assert.Equal(2, (await setup.Store.LoadAsync(setup.Settings)).IgnoredImports.Length);
    }

    [Fact]
    public async Task RestartedReviewDoesNotRetryAnInstallerIgnoredAfterItsCheckpoint()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string exe = "setup_known_game_1.2_(1234).exe";
        var file = root.CreateFile($"archive/Unsorted/{exe}", "original");
        root.CreateDirectory("archive", "Other");
        Configure(api);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("12", "Other", "Other"));
        var checkpoint = root.GetPath("profile/import.json");
        api.Failures["/products/11"] = System.Net.HttpStatusCode.Forbidden;
        var paused = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
            work: GogArchiveImportAction.Review, checkpointFile: checkpoint);
        Assert.True(paused.ReviewPaused);
        Assert.Equal("11", paused.BlockedProduct);
        var reference = Assert.Single(paused.Rows, row => row.Installer?.Reference.FileName == exe).Installer!.Reference;
        var ignored = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, paused.Manifest, [reference], false, paused, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, ignored.Status);

        using var restarted = new Api(["11"], ["11"]);
        Configure(restarted);
        await restarted.SignInAsync();
        using var monitor = new GogArchiveManifestTests.OpenMonitor([file]);
        var resumed = await restarted.Inventory.PreviewImportAsync(new GogArchiveManifestStore(), setup.Settings,
            work: GogArchiveImportAction.Continue, checkpointFile: checkpoint);
        Assert.False(resumed.ReviewPaused);
        Assert.DoesNotContain(resumed.Rows, row => row.Installer?.Reference == reference);
        Assert.Empty(restarted.RequestPaths);
        Assert.False(monitor.HasActivity());

        static void Configure(Api api) =>
            api.AddProduct("11", "Known Game", [], api.Group("windows", "en", "current", "1.2", api.Part(exe, "original")));
    }

    [Fact]
    public async Task IgnoreSavedDuringVerificationPreventsReceiptPublication()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string exe = "different_filename.exe";
        root.CreateFile($"archive/Archive Folder/{exe}", "original");
        api.AddProduct("11", "Game Title", [], api.Group("windows", "en", "current", "1.2", api.Part(exe, "original")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Game Title", "Archive Folder"));
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var row = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == exe);
        Assert.True(GogArchiveManifestStore.CanIgnoreImportRow(row));
        var pending = await api.Inventory.FindPendingVerificationAsync(setup.Store, setup.Settings, setup.Snapshot, null, default);
        var reference = Assert.Single(pending.Sets);
        var changed = false;
        var progress = new InlineProgress(value =>
        {
            if (value.BytesRead == 0 || changed)
                return;
            var ignore = setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest, [reference], false, preview, default)
                .GetAwaiter().GetResult();
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, ignore.Status);
            changed = true;
        });
        var adoption = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null, progress,
            importProducts: new HashSet<string> { "11" }, importInstallers: pending.Installers, unchanged: pending.Unchanged);
        Assert.True(changed);
        Assert.Equal(1, adoption.Metrics!.InstallerOpens);
        Assert.Empty(adoption.Items);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        var manifest = await setup.Store.LoadAsync(setup.Settings);
        Assert.Equal(reference, Assert.Single(manifest.IgnoredImports).Reference);
        Assert.Equal<GogArchiveAssignment>(setup.Snapshot.Assignments, manifest.Assignments);
    }

    private sealed class InlineProgress(Action<GogArchiveInventoryProgress> update) : IProgress<GogArchiveInventoryProgress>
    {
        public void Report(GogArchiveInventoryProgress value) => update(value);
    }

    [Fact]
    public async Task ExcludedMultipartSetSurvivesRestartAndNeverReachesMetadataReview()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string exe = "setup_known_game_1.2_(1234).exe";
        const string part = "setup_known_game_1.2_(1234)-1.bin";
        var files = new[] { root.CreateFile($"archive/Misc/{exe}", "original"),
            root.CreateFile($"archive/Misc/{part}", "part"), root.CreateFile("archive/Elsewhere/HELPER.EXE", "helper") };
        api.AddProduct("11", "Known Game", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        Assert.Equal(GogArchiveManifestStatus.Missing, setup.Snapshot.Status);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var set = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == exe);
        Assert.Equal(GogArchiveImportStatus.Provisional, set.Status);
        var requests = api.RequestPaths.ToArray();
        using (var monitor = new GogArchiveManifestTests.OpenMonitor(files))
        {
            var result = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest,
                [set.Installer!.Reference], false, preview, default);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
            var ignored = Assert.Single(result.Snapshot!.IgnoredImports);
            Assert.Equal("Misc/" + exe, ignored.RelativePath);
            Assert.Equal(new[] { exe, part }, ignored.Files);
            Assert.False(monitor.HasActivity());
        }
        Assert.Equal(requests, api.RequestPaths);

        using var restarted = new Api(["11"], ["11"]);
        restarted.AddProduct("11", "Known Game", []);
        await restarted.SignInAsync();
        var store = new GogArchiveManifestStore();
        var reviewed = await restarted.Inventory.PreviewImportAsync(store, setup.Settings,
            work: GogArchiveImportAction.Review);
        Assert.Equal("HELPER.EXE", Assert.Single(reviewed.Rows).Installer?.Reference.FileName);
        Assert.DoesNotContain("/products/11", restarted.RequestPaths);
        Assert.Equal(0, reviewed.Metrics.InstallerOpens);
        var restored = await store.ChangeImportIgnoresAsync(setup.Settings, reviewed.Manifest,
            [set.Installer!.Reference], true, null, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        Assert.Empty(restored.Snapshot!.IgnoredImports);
        Assert.Equal("original", File.ReadAllText(files[0]));
        Assert.Equal("part", File.ReadAllText(files[1]));
        var next = await restarted.Inventory.PreviewImportAsync(store, setup.Settings, work: GogArchiveImportAction.Review);
        Assert.Contains(next.Rows, row => row.Installer?.Reference.FileName == exe);
        Assert.Contains("/products/11", restarted.RequestPaths);
    }

    [Fact]
    public async Task InitialIgnoreDoesNotHideTheNeedForReceiptRecovery()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], []);
        root.CreateFile("archive/Tools/HELPER.EXE", "helper");
        root.CreateFile("archive/Other/" + GogArchivePackageReceipt.Prefix + "invalid.json", "{");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Assert.False(preview.CanInitializeIgnoreManifest);
        var helper = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == "HELPER.EXE");
        var result = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest,
            [helper.Installer!.Reference], false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked, result.Status);
        Assert.Equal(GogArchiveManifestStatus.Missing, (await setup.Store.LoadAsync(setup.Settings)).Status);
    }

    [Fact]
    public async Task ConfirmedReceiptsAndConcurrentAssignmentsTakePrecedence()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        const string recorded = "setup_recorded_1.2_(1234).exe";
        const string other = "helper.EXE";
        root.CreateFile("archive/Recorded/" + recorded, "official");
        root.CreateFile("archive/Unsorted/" + other, "manual");
        api.AddProduct("11", "Recorded", [], api.Group("windows", "en", "en1", "1", api.Part(recorded, "official")));
        api.AddProduct("12", "Other Game", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Recorded", "Recorded"));
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api, setup));
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var proven = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == recorded);
        var unassigned = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == other);
        Assert.True(proven.IsRegisteredInstaller);
        Assert.False(GogArchiveManifestStore.CanIgnoreImportRow(proven));
        var refused = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest,
            [proven.Installer!.Reference, unassigned.Installer!.Reference], false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked, refused.Status);
        Assert.Empty((await setup.Store.LoadAsync(setup.Settings)).IgnoredImports);

        // A registered product added after the preview retains its assignment.
        var registered = await GogArchiveManifestTests.Save(setup.Store, setup.Settings, preview.Manifest,
            new("12", "Other Game", "Unsorted", InstallerSets: [unassigned.Installer.Reference]));
        var stale = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest,
            [unassigned.Installer.Reference], false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, stale.Status);
        Assert.Contains(registered.Assignments, entry => entry.ProductId == "12");
        var read = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(receipt.GenerationId, Assert.Single(read.Receipts).GenerationId);
        var integrity = await setup.Store.CheckGenerationIntegrityAsync(setup.Settings, receipt, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, integrity.Status);
        Assert.Equal(GogArchiveIntegrityFinding.Match, Assert.Single(integrity.Files).Finding);
    }

    [Fact]
    public async Task BackupRoundTripsExclusionsAndMergesOnlySelectedEntries()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], []);
        root.CreateFile("archive/Helpers/BUCK1.EXE", "helper");
        root.CreateFile("archive/Tools/INSTALL.EXE", "tool");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var result = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest,
            preview.Rows.Select(row => row.Installer!.Reference), false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
        var primary = GogArchiveManifestTests.Primary(root);
        var original = File.ReadAllBytes(primary);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(GogArchiveBackupTests.Content(setup.Settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Archive.Status);
        File.Delete(primary);
        var plan = Assert.IsType<PreparedArchiveRestore>(await service.PreviewArchiveRestoreAsync(backup.FilePath, setup.Settings));
        var rows = plan.Plan.Entries.Where(row => row.CanSelect && row.IgnoredImport != null).ToArray();
        Assert.Equal(2, rows.Length);
        var selective = await service.RestoreArchiveMetadataAsync(plan, setup.Settings, [rows[0].Key]);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(selective.Entries).Outcome);
        Assert.Equal(rows[0].Path, Assert.Single((await setup.Store.LoadAsync(setup.Settings)).IgnoredImports).RelativePath);
        var remaining = Assert.IsType<PreparedArchiveRestore>(await service.PreviewArchiveRestoreAsync(backup.FilePath, setup.Settings));
        Assert.Equal(rows[1].Key, Assert.Single(remaining.Plan.Entries, row => row.CanSelect).Key);
        var merged = await service.RestoreArchiveMetadataAsync(remaining, setup.Settings, [rows[1].Key]);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(merged.Entries).Outcome);
        Assert.Equal(original, File.ReadAllBytes(primary));

        var json = JsonNode.Parse(original)!.AsObject();
        json["ignoredImports"]![0]!["directory"] = "../outside";
        File.WriteAllText(primary, json.ToJsonString());
        Assert.NotEqual(GogArchiveManifestStatus.Ready, (await setup.Store.LoadAsync(setup.Settings)).Status);
    }

    [Fact]
    public Task DesktopCanIgnoreAndRestoreMultipleEntriesWithoutRefreshingTheInventory()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            await ExerciseDesktopAsync(windows.Owner, waitForFrame: false);
        }).WaitAsync(TimeSpan.FromSeconds(25));
    }

    internal static async Task ExerciseDesktopAsync(Window owner, bool waitForFrame)
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Confirmed", []);
        root.CreateFile("archive/Confirmed/INSTALL.EXE", "confirmed");
        root.CreateFile("archive/Tools/BUCK1.EXE", "helper");
        root.CreateFile("archive/Mods/setup_example_mod_1.0.exe", "mod");
        root.CreateFile("archive/Mods/setup_example_mod_1.0-1.bin", "part");
        var untouched = root.CreateDirectory("archive", "Unrelated");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("11", "Confirmed", "Confirmed", InstallerSets: [new("Confirmed", "INSTALL.EXE")]));
        var timeout = TimeSpan.FromSeconds(8);
        GogArchiveOfferSnapshot? pickerOffer = null;
        using var vm = CreateViewModel((_, offer) => pickerOffer = offer);
        var archive = new GogArchiveInventoryView { DataContext = vm, Width = 1000, Height = 670 };
        archive.Show(owner);
        try
        {
            await vm.LoadAssignments.ExecuteAsync(null).WaitAsync(timeout);
            var initialOverview = await setup.Store.LoadOverviewAsync(setup.Settings);
            var comparison = new GogArchiveComparison(GogArchiveComparisonStatus.Complete,
                api.Inventory.ComparisonAccountGeneration, [], [], new(0, 0, 0, 0, 0, TimeSpan.Zero));
            vm.SetKnownArchiveUpdates(new(setup.Settings, initialOverview, comparison));
            vm.SelectedArchiveTab = 2;
            vm.ImportFilter = Assert.Single(vm.ImportFilters, filter => filter.Key == null);
            await vm.FindImportSuggestions.ExecuteAsync(null).WaitAsync(timeout);
            if (waitForFrame)
                await Render(archive);
            var controls = archive.GetVisualDescendants().ToArray();
            var toggle = Assert.Single(controls.OfType<CheckBox>(), box => Equals(box.Content, GogArchiveStrings.ImportShowIgnored));
            var ignore = Assert.Single(controls.OfType<Button>(), button => Equals(button.Content, GogArchiveStrings.ImportIgnoreSelected));
            var restore = Assert.Single(controls.OfType<Button>(), button => Equals(button.Content, GogArchiveStrings.ImportRestoreIgnored));
            var list = Assert.Single(controls.OfType<ListBox>(), item => ReferenceEquals(item.ItemsSource, vm.ImportRows));
            var confirmed = Assert.Single(vm.ImportRows, row => row.PreviousProductId == "11");
            list.SelectedItem = confirmed;
            Assert.False(ignore.IsEffectivelyEnabled);
            var selected = vm.ImportRows.Where(row => row.CanIgnore).ToArray();
            Assert.Equal(2, selected.Length);
            foreach (var row in selected)
                row.Chosen = true;

            var requests = api.RequestPaths.ToArray();
            var scans = api.InventoryErrors.Reports.Count();
            using var monitor = new GogArchiveManifestTests.OpenMonitor([untouched]);
            await Click(ignore, () => vm.IgnoreSelectedImports.ExecutionTask);
            Assert.Same(confirmed, Assert.Single(vm.ImportRows));
            Assert.Equal(2, (await setup.Store.LoadAsync(setup.Settings)).IgnoredImports.Length);
            Assert.Contains("2", vm.IgnoredImportCount);
            vm.DownloadInstaller.Execute(null);
            Assert.Same(comparison, pickerOffer?.Comparison);
            Assert.Equal((await setup.Store.LoadOverviewAsync(setup.Settings)).ManifestStamp, pickerOffer?.Overview.ManifestStamp);
            toggle.IsChecked = true;
            var ignored = vm.ImportRows.Where(row => row.IsIgnored).ToArray();
            Assert.Equal(2, ignored.Length);
            foreach (var row in ignored)
                row.Chosen = true;
            await Click(restore, () => vm.RestoreIgnoredImports.ExecutionTask);
            Assert.Equal(3, vm.ImportRows.Count);
            Assert.DoesNotContain(vm.ImportRows, row => row.IsIgnored);
            Assert.Empty((await setup.Store.LoadAsync(setup.Settings)).IgnoredImports);

            // A focused row can also be excluded without marking any rows.
            list.SelectedItem = Assert.Single(vm.ImportRows, row => row.SourceFolder == "Tools");
            await Click(ignore, () => vm.IgnoreSelectedImports.ExecutionTask);
            Assert.Single(vm.ImportRows, row => row.IsIgnored);
            using var reopened = CreateViewModel();
            await reopened.LoadAssignments.ExecuteAsync(null).WaitAsync(timeout);
            reopened.ShowIgnoredImportRows = true;
            reopened.SelectedImportRow = Assert.Single(reopened.ImportRows);
            Assert.True(reopened.RestoreIgnoredImports.CanExecute(null));
            await reopened.RestoreIgnoredImports.ExecuteAsync(null).WaitAsync(timeout);
            Assert.Empty(reopened.ImportRows);
            Assert.Equal(requests, api.RequestPaths);
            Assert.Equal(scans, api.InventoryErrors.Reports.Count());
            Assert.False(monitor.HasActivity());
        }
        finally { archive.Close(); }

        GogArchiveInventoryViewModel CreateViewModel(Action<string?, GogArchiveOfferSnapshot?>? openPicker = null) =>
            new(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
                _ => throw new InvalidOperationException("The selected import operation must not change any assignments."),
                setup.Store, downloadInstaller: openPicker);

        async Task Click(Button button, Func<Task?> execution)
        {
            Assert.True(button.IsEffectivelyEnabled);
            ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Assert.IsAssignableFrom<Task>(execution()).WaitAsync(timeout);
        }

        async Task Render(Window window)
        {
            var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.RequestAnimationFrame(_ => frame.TrySetResult());
            await frame.Task.WaitAsync(timeout);
        }
    }
}
