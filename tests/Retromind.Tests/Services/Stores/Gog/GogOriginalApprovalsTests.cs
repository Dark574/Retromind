using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogOriginalApprovalsTests
{
    private static readonly GogOriginalVariant English = new(GogInstallPlatform.Windows, "en", "main");
    private const string Primary = "setup_example_game.exe";
    private const string Part = "setup_example_game-1.bin";
    private static GogArchiveAssignment Bound(params string[] files) => new("11", "Example Game", "Game",
        InstallerSets: files.Select(name => new GogArchiveInstallerReference("Game", name)).ToImmutableArray());

    [Fact]
    public async Task MultipartApprovalPinsEveryByteReusesHashesAndRejectsChangedFilesAndStaleDialogs()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var primary = root.CreateFile("archive/Game/" + Primary, "exe");
        var part = root.CreateFile("archive/Game/" + Part, "part");
        var mod = root.CreateFile("archive/Game/setup_example_game_mod.exe", "own");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(Primary, Path.GetFileName(mod)));
        using var modReads = new GogArchiveManifestTests.OpenMonitor([mod]);
        var rows = await setup.Store.ReadOriginalsAsync(setup.Settings);
        Assert.True(rows.Single(r => r.Key.Installer.FileName == Path.GetFileName(mod)).Protected);
        var original = rows.Single(r => !r.Protected);
        Assert.Equal(2, original.Parts.Length);
        Assert.Null(original.ProvenVariant);
        await Assert.ThrowsAsync<IOException>(() => setup.Store.SaveOriginalsAsync(setup.Settings, [new(original, GogOriginalDecisionKind.Approved)]));
        long bytes = 0;
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(original, GogOriginalDecisionKind.Approved, English)], new ProgressCounter(n => bytes = n));
        Assert.Equal(7, bytes);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        var store = new GogArchiveManifestStore();
        async Task<GogOriginalSet> Read() => (await store.ReadOriginalsAsync(setup.Settings)).Single(r => r.Key == original.Key);
        var saved = await Read();
        Assert.True(saved.Current);
        Assert.Equal(English, saved.Decision!.Variant);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("part"))), saved.Decision.LocalParts.Single(p => p.Name == Part).Sha256);
        await Assert.ThrowsAsync<IOException>(() => store.SaveOriginalsAsync(setup.Settings, [new(original, GogOriginalDecisionKind.Excluded)]));
        using (var watch = new GogArchiveManifestTests.OpenMonitor([primary, part]))
        {
            await store.SaveOriginalsAsync(setup.Settings, [new(saved, GogOriginalDecisionKind.Revoked)]);
            var revoked = await Read();
            Assert.Equal(GogOriginalDecisionKind.Revoked, revoked.Decision!.Kind);
            await store.SaveOriginalsAsync(setup.Settings, [new(revoked, GogOriginalDecisionKind.Approved, English with { Language = "de" })]);
            Assert.NotEqual(saved.Decision.Revision, (await Read()).Decision!.Revision);
            Assert.False(watch.HasActivity());
        }
        var reviewed = await Read();
        File.WriteAllText(part, "edit");
        Assert.False((await Read()).Current);
        await Assert.ThrowsAsync<IOException>(() => store.SaveOriginalsAsync(setup.Settings, [new(reviewed, GogOriginalDecisionKind.Approved, English)]));
        root.CreateFile("archive/Game/setup_example_game-3.bin", "gap");
        Assert.True((await Read()).Protected);
        Assert.False(modReads.HasActivity());
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/products/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("setup_realrtcw_5.44c-1.5ee_(64bit)_(95148)", false, null)]
    [InlineData("setup_realrtcw_5.44c-1.5ee_(64bit)_(95148)", true, nameof(GogOriginalProtection.IncompleteSet))]
    [InlineData("setup_realrtcw_-_cursed_sands_5.44c-1.5ee_(64bit)_(95148)", false, null)]
    [InlineData("setup_realrtcw_mod_5.44c-1.5ee_(64bit)_(95148)", false, nameof(GogOriginalProtection.AuxiliaryInstaller))]
    [InlineData("setup_another_game_5.44c-1.5ee_(64bit)_(95148)", false, null)]
    [InlineData("setup_realrtcw_5.44c-1.5ee", false, null)]
    public async Task ConfirmedMultipartOriginalCanBeApprovedWithoutInterpretingItsVersion(
        string stem, bool numberingGap, string? protection)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["1598952307"], ["1598952307"]);
        const string folder = "Return to Castle Wolfenstein";
        var filename = stem + ".exe";
        var partName = stem + (numberingGap ? "-2.bin" : "-1.bin");
        var primary = root.CreateFile($"archive/{folder}/{filename}", "setup");
        var part = root.CreateFile($"archive/{folder}/{partName}", "part");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("1598952307", "RealRTCW", folder, InstallerSets: [new(folder, filename)]));

        GogOriginalSet original;
        using (var watch = new GogArchiveManifestTests.OpenMonitor([primary, part]))
        {
            original = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
            Assert.Equal(protection, original.Protection?.Kind.ToString());
            Assert.Equal(2, original.Parts.Length);
            Assert.Null(original.ProvenVariant);
            Assert.Null(original.Version);
            Assert.False(watch.HasActivity());
        }

        if (protection != null)
        {
            Assert.NotEqual(Retromind.Resources.GogArchiveStrings.OriginalProtected, new GogArchiveInventoryViewModel.OriginalApprovalRow(original, []).Status);
            await Assert.ThrowsAsync<IOException>(() => setup.Store.SaveOriginalsAsync(setup.Settings,
                [new(original, GogOriginalDecisionKind.Approved, English)]));
        }
        else
        {
            await setup.Store.SaveOriginalsAsync(setup.Settings, [new(original, GogOriginalDecisionKind.Approved, English)]);
            var approved = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
            Assert.True(approved.Approved);
            Assert.Equal(English, approved.Decision!.Variant);
            Assert.Equal(2, approved.Decision.LocalParts.Length);
            Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        }
        Assert.True(File.Exists(primary));
        Assert.True(File.Exists(part));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task InstallerDetailsApproveWithoutLookingUpVariantsAndPreserveOtherDecisions()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var filenames = Enumerable.Range(1, 5).Select(i => $"setup_example_game_{i}.2.exe")
            .Append("setup_example_game_mod.exe").ToArray();
        foreach (var name in filenames) root.CreateFile("archive/Game/" + name, name);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(filenames));
        var sets = await setup.Store.ReadOriginalsAsync(setup.Settings);
        GogOriginalSet Find(int index) => sets.Single(row => row.Key.Installer.FileName == filenames[index]);
        await setup.Store.SaveOriginalsAsync(setup.Settings,
        [
            new(Find(1), GogOriginalDecisionKind.Approved, English),
            new(Find(2), GogOriginalDecisionKind.Later),
            new(Find(3), GogOriginalDecisionKind.Excluded),
            new(Find(4), GogOriginalDecisionKind.Revoked)
        ]);
        var saved = (await setup.Store.ReadOriginalsAsync(setup.Settings)).ToDictionary(set => set.Key, set => set.Decision);
        api.AddProduct("11", "Example Game", [],
            api.Group("windows", "en", "installer_windows_en_alt", "1", api.Part("setup_a.exe", "a")),
            api.Group("windows", "en", "installer_windows_en", "2", api.Part("setup_b.exe", "b")));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(6, model.SelectedInstallerSets.Count);
        foreach (var expected in filenames)
        {
            model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == expected);
            var set = model.SelectedOriginalApproval!.Set;
            Assert.Equal(saved[set.Key]?.Kind, set.Decision?.Kind);
            Assert.Equal(saved[set.Key]?.Kind == GogOriginalDecisionKind.Approved, model.CanRevokeOriginal);
        }
        Assert.True(model.SelectedOriginalApproval!.Set.Protected);
        model.TitleSearch = "nonexistent";
        Assert.Empty(model.ArchiveRows);
        model.TitleSearch = "Example Game";
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == filenames[0]);
        Assert.Equal(filenames[0], model.SelectedOriginalApproval!.Set.Key.Installer.FileName);
        Assert.Empty(api.RequestPaths);

        var original = model.SelectedOriginalApproval!;
        Assert.True(model.ApproveOriginal.CanExecute(null));
        Assert.Null(original.Restriction.Language);
        Assert.Null(original.Restriction.Group);
        await model.ApproveOriginal.ExecuteAsync(null);
        Assert.Equal(original.Restriction, model.SelectedOriginalApproval!.Set.Decision!.Variant);
        foreach (var other in (await setup.Store.ReadOriginalsAsync(setup.Settings)).Where(set => set.Key != original.Set.Key))
            Assert.Equal(saved[other.Key]?.Revision, other.Decision?.Revision);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task ProviderReceiptProvesVariantWithoutReadingPayloadOrGrantingExistingCleanupRights()
    {
        using var root = new TemporaryDirectory();
        using var api = GogArchiveAdoptionTests.SingleProduct("original");
        var file = root.CreateFile("archive/Game/setup.sh", "original");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api, setup));
        var receiptPath = Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));
        var before = File.ReadAllBytes(receiptPath);
        using var watch = new GogArchiveManifestTests.OpenMonitor([file]);
        var row = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.False(row.Protected);
        Assert.Equal("main", row.ProvenVariant!.Group);
        await Assert.ThrowsAsync<IOException>(() => setup.Store.SaveOriginalsAsync(setup.Settings,
            [new(row, GogOriginalDecisionKind.Approved, row.ProvenVariant with { Group = "other" })]));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(row, GogOriginalDecisionKind.Approved, row.ProvenVariant)]);
        var current = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.Equal(receipt.GenerationId, current.Decision!.Generation);
        Assert.Empty(current.Decision.LocalParts);
        Assert.True(current.Current);
        Assert.Equal(before, File.ReadAllBytes(receiptPath));
        Assert.False(watch.HasActivity());
    }

    [Fact]
    public async Task HistoricalReceiptReusesEveryDigestWithoutRequestingVariants()
    {
        using var root = new TemporaryDirectory();
        using var api = GogArchiveAdoptionTests.SingleProduct("current");
        const string folder = "Game";
        const string name = "setup.sh";
        const string old = "older";
        var file = root.CreateFile($"archive/{folder}/{name}", old);
        var revision = new string('A', 64);
        var payload = new GogInstallerPayload(1, revision, [new(name, old.Length,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(old))))]);
        root.CreateFile($"archive/{folder}/.retromind-gog-123-linux-{revision}", "");
        root.CreateFile($"archive/{folder}/.retromind-gog-payload-v1-{revision}.json", System.Text.Json.JsonSerializer.Serialize(payload));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("123", "Game", folder));
        var scan = await api.Inventory.ScanAsync(setup.Settings);
        var historical = Assert.Single(scan.Directories.Single(d => d.RelativePath == folder).Packages, p => p.Evidence == GogArchiveEvidence.Historical);
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api, setup, new(folder, historical)));
        var requests = api.RequestPaths.ToArray();
        using var monitor = new GogArchiveManifestTests.OpenMonitor([file]);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        var before = model.SelectedOriginalApproval!;
        Assert.Null(before.Restriction.Language);
        Assert.Null(before.Restriction.Group);
        Assert.Equal(requests, api.RequestPaths);
        Assert.False(before.HasVerifiedReplacement);
        await model.ApproveOriginal.ExecuteAsync(null);
        Assert.Equal(requests, api.RequestPaths);
        var adopted = model.SelectedOriginalApproval!.Set;
        Assert.True(adopted.Approved);
        Assert.Equal(receipt.GenerationId, adopted.Decision?.Generation);
        Assert.Empty(adopted.Decision!.LocalParts);
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task CancellationCheckpointsOnlyCompleteSetsAndResumeSkipsDocumentedBytes()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var first = root.CreateFile("archive/Game/" + Primary, "old");
        const string second = "setup_example_game_1.2.exe";
        root.CreateFile("archive/Game/" + second, "data");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(Primary, second));
        var sets = await setup.Store.ReadOriginalsAsync(setup.Settings);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Store.SaveOriginalsAsync(setup.Settings,
            sets.Select(s => new GogOriginalSelection(s, GogOriginalDecisionKind.Approved, English)).ToArray(),
            new ProgressCounter(n => { if (n > 3) cancel.Cancel(); }), cancel.Token));
        var resumed = await setup.Store.ReadOriginalsAsync(setup.Settings);
        Assert.True(Assert.Single(resumed, s => s.Decision != null).Current);
        using var watch = new GogArchiveManifestTests.OpenMonitor([first]);
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(Assert.Single(resumed, s => s.Decision == null), GogOriginalDecisionKind.Approved, English)]);
        Assert.False(watch.HasActivity());
        Assert.All(await setup.Store.ReadOriginalsAsync(setup.Settings), s => Assert.True(s.Current));
    }

    [Theory]
    [InlineData("bak")]
    [InlineData("backup")]
    [InlineData("emergency")]
    public async Task RestoringEarlierMetadataCannotReinstateARevokedApproval(string source)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Game/" + Primary, "original");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(Primary));
        var store = setup.Store;
        var settings = setup.Settings;
        async Task<GogOriginalSet> Read() => Assert.Single(await store.ReadOriginalsAsync(settings));
        await store.SaveOriginalsAsync(settings, [new(await Read(), GogOriginalDecisionKind.Approved, English)]);
        var backup = (await store.CaptureBackupAsync(settings, () => DateTimeOffset.UtcNow, default)).Data!;
        Assert.DoesNotContain(backup.Files, f => f.Path == GogArchiveManifestStore.OriginalsFile);
        var once = await Read();
        if (source == "bak")
        {
            var removed = await store.RemoveAsync(settings, setup.Snapshot, "11");
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, removed.Status);
            var previous = await store.ReadPreviousManifestAsync(settings, removed.Snapshot!);
            var result = await store.RestoreAsync(settings, removed.Snapshot!, previous);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
        }
        else
        {
            await store.SaveOriginalsAsync(settings, [new(once, GogOriginalDecisionKind.Revoked)]);
            var path = GogArchiveManifestTests.Primary(root);
            if (source == "emergency") File.WriteAllText(path, "{bad");
            else File.Delete(path);
            var plan = await store.PreviewBackupRestoreAsync(settings, backup, default);
            var key = source == "emergency" ? GogArchiveEmergencyReview.EntryKey : Assert.Single(plan.Entries, x => x.Assignment != null).Key;
            Assert.Equal(GogArchiveRestoreStatus.Finished, (await store.RestoreBackupAsync(settings, plan, [key], default)).Status);
        }
        Assert.Equal(GogOriginalDecisionKind.Revoked, (await Read()).Decision!.Kind);
        Assert.NotEqual(once.Decision!.Revision, (await Read()).Decision!.Revision);
    }

    [Fact]
    public async Task MissingCorruptDocumentAndChangedMediumCannotGrantPermission()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Game/" + Primary, "original");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(Primary));
        var store = setup.Store;
        var set = Assert.Single(await store.ReadOriginalsAsync(setup.Settings));
        await store.SaveOriginalsAsync(setup.Settings, [new(set, GogOriginalDecisionKind.Approved, English)]);
        var doc = root.GetPath("archive", GogArchiveManifestStore.OriginalsFile);
        File.WriteAllText(doc, File.ReadAllText(doc).Replace("main", "changed", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadOriginalsAsync(setup.Settings));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveOriginalsAsync(setup.Settings, [new(set, GogOriginalDecisionKind.Approved, English)]));
        File.Delete(doc);
        Assert.Null(Assert.Single(await store.ReadOriginalsAsync(setup.Settings)).Decision);
        Directory.Move(root.GetPath("archive"), root.GetPath("other"));
        root.CreateFile("archive/Game/" + Primary, "original");
        GogArchiveManifestTests.Confirm(root);
        await Assert.ThrowsAsync<GogArchiveVolumeException>(() => store.SaveOriginalsAsync(setup.Settings, [new(set, GogOriginalDecisionKind.Approved, English)]));
        Assert.False(File.Exists(doc));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeavingImportPreservesTheAssignmentWithoutCreatingAnOriginalDecision(bool automatic)
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Example Game/" + Primary, "old");
        api.AddProduct("11", "Example Game", [], api.Group("windows", "en", "main", "1", api.Part("setup_replacement.exe", "other")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        Assert.True(GogArchiveVolume.TryReadConfirmedIdentity(setup.Settings, out var id, out _));
        var settings = automatic ? setup.Settings.AllowFutureCleanup(id) : setup.Settings;
        var confirmations = new List<string>();
        using var inventory = new GogArchiveInventoryViewModel(api.Inventory, () => settings, () => Task.FromResult<string?>(null),
            prompt => { confirmations.Add(prompt); return Task.FromResult(true); }, setup.Store);
        await inventory.LoadAssignments.ExecuteAsync(null);
        inventory.OpenLocalImport.Execute(null);
        await inventory.FindImportSuggestions.ExecuteAsync(null);
        inventory.SelectAllImportSuggestions.Execute(null);
        await inventory.SaveAndVerifyImport.ExecuteAsync(null);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        var previousConfirmations = confirmations.Count;
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)inventory.BackToArchive).ExecuteAsync(null);
        Assert.True(inventory.IsArchiveHome);
        Assert.Equal(previousConfirmations, confirmations.Count);
        Assert.Equal(Primary, Assert.Single(inventory.SelectedInstallerSets).Name);
        Assert.Null(Assert.Single(await setup.Store.ReadOriginalsAsync(settings)).Decision);
        Assert.False(File.Exists(root.GetPath("archive", GogArchiveManifestStore.OriginalsFile)));
    }

    [Theory]
    [InlineData("competing binding")]
    [InlineData("hard link")]
    [InlineData("ignored")]
    public async Task ForeignSharedAndIgnoredPartsProtectTheEntireSet(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Game/" + Primary, "exe");
        var part = root.CreateFile("archive/Game/" + Part, "part");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(Primary));
        if (scenario == "competing binding")
        {
            var set = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
            await setup.Store.SaveOriginalsAsync(setup.Settings, [new(set, GogOriginalDecisionKind.Approved, English)]);
            await GogArchiveManifestTests.Save(setup.Store, setup.Settings, setup.Snapshot,
                new("12", "Other", "Game", InstallerSets: [new("Game", Part)]));
        }
        else if (scenario == "hard link")
            GogArchiveManifestTests.MountCommand("ln", part, root.GetPath("other.bin"));
        else
        {
            var path = GogArchiveManifestTests.Primary(root);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            json["ignoredImports"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                { ["directory"] = "Game", ["files"] = new System.Text.Json.Nodes.JsonArray(Part) });
            File.WriteAllText(path, json.ToJsonString());
        }
        var original = (await setup.Store.ReadOriginalsAsync(setup.Settings)).Single(r => r.Key.ProductId == "11");
        Assert.True(original.Protected);
        await Assert.ThrowsAsync<IOException>(() => setup.Store.SaveOriginalsAsync(setup.Settings, [new(original, GogOriginalDecisionKind.Approved, English)]));
        if (scenario == "competing binding")
        {
            var result = await setup.Store.RemoveAsync(setup.Settings, await setup.Store.LoadAsync(setup.Settings), "12");
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
            var unshared = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
            Assert.False(unshared.Approved);
            Assert.Equal(GogOriginalDecisionKind.Revoked, unshared.Decision?.Kind);
        }
        else Assert.False(File.Exists(root.GetPath("archive", GogArchiveManifestStore.OriginalsFile)));
    }

    [Fact]
    public async Task AStoredExclusionSurvivesOpeningTheArchiveAndCanBeExplicitlyChanged()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var file = root.CreateFile("archive/Game/" + Primary, "exe");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(Primary));
        var set = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(set, GogOriginalDecisionKind.Excluded)]);
        var excluded = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings)).Decision!;
        api.AddProduct("11", "Example Game", [], api.Group("windows", "en", "main", "1", api.Part("setup_a.exe", "a")));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        using (var watch = new GogArchiveManifestTests.OpenMonitor([file]))
        {
            await model.LoadAssignments.ExecuteAsync(null);
            Assert.Equal(GogOriginalDecisionKind.Excluded, model.SelectedOriginalApproval!.Set.Decision?.Kind);
            Assert.True(model.CanApproveOriginal);
            Assert.Null(model.SelectedOriginalApproval.Restriction.Language);
            Assert.Null(model.SelectedOriginalApproval.Restriction.Group);
            Assert.Equal(excluded.Revision, Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings)).Decision?.Revision);
            Assert.False(watch.HasActivity());
        }
        await model.ApproveOriginal.ExecuteAsync(null);
        Assert.True(model.SelectedOriginalApproval!.Set.Approved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateMount_ReattachedExtArchiveRetainsDecisionAndAMediaSwapBeforePublicationFailsClosed(bool historical)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var target = root.CreateDirectory("archive");
        var backing = root.CreateDirectory("disk");
        var other = root.CreateDirectory("other");
        root.CreateFile("disk/Game/" + Primary, "installer");
        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, target);
        var swapped = false;
        try
        {
            var setup = await GogArchiveAdoptionTests.Prepare(root, api, Bound(Primary));
            var volume = GogArchiveVolume.Validate(setup.Settings);
            Assert.NotNull(volume.ReadCleanupBinding());
            var settings = setup.Settings.AllowFutureCleanup(volume.ArchiveId!, volume.ReadCleanupBinding());
            var set = Assert.Single(await setup.Store.ReadOriginalsAsync(settings));
            await setup.Store.SaveOriginalsAsync(settings, [new(set, GogOriginalDecisionKind.Approved, English)]);
            var path = Path.Combine(target, GogArchiveManifestStore.OriginalsFile);
            if (historical)
            {
                var document = GogOriginalDecisionCompatibilityTests.ReadDocument(path);
                GogOriginalDecisionCompatibilityTests.MakeHistorical(document, Primary,
                    GogOriginalDecisionCompatibilityTests.Fingerprint(target, setup.Snapshot, set));
                GogOriginalDecisionCompatibilityTests.WriteDocument(path, document);
            }
            var original = File.ReadAllBytes(path);
            using var pin = new Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle(target,
                Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(target)!.Value);
            GogArchiveManifestTests.MountCommand("umount", "-l", target);
            GogArchiveManifestTests.MountCommand("mount", "--bind", backing, target);
            Assert.NotEqual(volume.MountId, GogArchiveVolume.Validate(settings).MountId);
            var after = Assert.Single(await setup.Store.ReadOriginalsAsync(settings));
            Assert.Equal(historical ? GogOriginalApprovalStatus.ReconfirmationRequired : GogOriginalApprovalStatus.Valid, after.ApprovalStatus);
            Assert.Equal(original, File.ReadAllBytes(path));
            var store = new GogArchiveManifestStore((phase, name) =>
            {
                if (phase != GogArchiveManifestCheckpoint.BeforeRename || name != GogArchiveManifestStore.OriginalsFile) return;
                GogArchiveManifestTests.MountCommand("mount", "--bind", other, target);
                swapped = true;
            });
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveOriginalsAsync(settings, [new(after, GogOriginalDecisionKind.Revoked)]));
            Assert.True(swapped);
            Assert.Empty(Directory.GetFileSystemEntries(other));
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(backing, GogArchiveManifestStore.OriginalsFile)));
        }
        finally
        {
            if (swapped) GogArchiveManifestTests.MountCommand("umount", target);
            GogArchiveManifestTests.MountCommand("umount", target);
        }
    }

    private sealed class ProgressCounter(Action<long> progress) : IProgress<long>
    {
        public void Report(long value) => progress(value);
    }
}
