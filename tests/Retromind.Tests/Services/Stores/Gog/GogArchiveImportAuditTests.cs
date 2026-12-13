using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveImportAuditTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecheckingAnotherVariantPreservesTheFaultySetFinding(bool separateRun)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string english = "setup_game_en_1.0.exe";
        const string german = "setup_game_de_1.0.exe";
        const string part = "setup_game_de_1.0-1.bin";
        var good = new GogArchiveInstallerReference("Game", english);
        var bad = new GogArchiveInstallerReference("Game", german);
        root.CreateFile($"archive/Game/{english}", "english");
        root.CreateFile($"archive/Game/{german}", "deutsch");
        var damaged = root.CreateFile($"archive/Game/{part}", "bad data");
        AddOffers(api);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("11", "Game", "Game", InstallerSets: [good, bad]));
        var first = await Verify(api, bad);
        Assert.Equal(GogArchivePartStatus.Different, Assert.Single(Assert.Single(first.Items).PartIssues!).Status);
        Assert.Equal(bad, Assert.Single(await Findings()).LocalInstaller);

        using var other = new Api(["11"], ["11"]);
        AddOffers(other);
        await other.SignInAsync();
        GogArchiveAdoptionTests.Saved(await Verify(separateRun ? other : api, good));
        Assert.Equal(bad, Assert.Single(await Findings()).LocalInstaller);

        File.WriteAllText(damaged, "gog data");
        GogArchiveAdoptionTests.Saved(await Verify(api, bad));
        Assert.Empty(await Findings());

        void AddOffers(Api fixture) => fixture.AddProduct("11", "Game", [],
            fixture.Group("windows", "en", "en", "1.0", fixture.Part(english, "english")),
            fixture.Group("windows", "de", "de", "1.0", fixture.Part(german, "deutsch"), fixture.Part(part, "gog data")));

        Task<GogArchiveAdoptionResult> Verify(Api fixture, GogArchiveInstallerReference reference) =>
            fixture.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null,
                importProducts: new HashSet<string> { "11" },
                importInstallers: new GogArchiveInstallerReference?[] { reference }.ToLookup(_ => "11"));

        async Task<GogArchiveAdoptionItem[]> Findings() => api.Inventory
            .ReadImportVerificationIssues(setup.Settings, await setup.Store.LoadOverviewAsync(setup.Settings)).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialPendingCheckLetsTheReadableSetProceedAndKeepsTheRestOpen(bool explicitBinding)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        const string installer = "setup_accessible.sh";
        root.CreateFile($"archive/Accessible/{installer}", "accessible payload");
        root.CreateDirectory("archive", "Blocked");
        var blockedPath = explicitBinding ? "Blocked/setup_blocked.sh" : "Blocked/Unreadable";
        if (explicitBinding)
            File.CreateSymbolicLink(root.GetPath("archive", blockedPath), root.CreateFile("outside/setup_blocked.sh", "another payload"));
        else
            Directory.CreateSymbolicLink(root.GetPath("archive", blockedPath), root.CreateDirectory("outside"));
        api.AddProduct("11", "Accessible", [], api.Group("linux", "en", "one", "1", api.Part(installer, "accessible payload")));
        api.AddProduct("12", "Blocked", []);
        var blocked = new GogArchiveAssignment("12", "Blocked", "Blocked",
            InstallerSets: explicitBinding ? [new("Blocked", "setup_blocked.sh")] : []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new("11", "Accessible", "Accessible"), blocked);

        var pending = await api.Inventory.FindPendingVerificationAsync(setup.Store, setup.Settings, setup.Snapshot, null, default);
        Assert.Equal(new("Accessible", installer), Assert.Single(pending.Sets));
        Assert.Empty(api.RequestPaths);
        Assert.Equal(GogArchiveLocalStatus.Partial, pending.Status);
        Assert.Equal(new(blockedPath, GogArchiveScanGapReason.UnsafeEntry), Assert.Single(pending.Unscanned));

        var confirmations = new List<string>();
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            prompt => { confirmations.Add(prompt); return Task.FromResult(true); }, setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        model.OpenLocalImport.Execute(null);
        await model.ResumeImport.ExecuteAsync(null);
        var prompt = Assert.Single(confirmations);
        Assert.Contains(blockedPath, prompt);
        Assert.Contains(installer, prompt);
        Assert.Equal(installer, Assert.Single(model.LastImportVerification!.Rows, row => row.Successful).Installer);
        Assert.Contains(blockedPath, model.ImportStatus);
        Assert.Contains(blockedPath, model.LastImportVerification.BuildReport());
        Assert.DoesNotContain("/products/12", api.RequestPaths);
        Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));

        api.RequestPaths.Clear();
        await model.ResumeImport.ExecuteAsync(null);
        Assert.Single(confirmations);
        Assert.Contains(blockedPath, model.ImportStatus);
        Assert.Empty(api.RequestPaths);
        Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));
    }

    [Fact]
    public async Task ALocallyRemovedUnboundInstallerNoLongerShowsItsOldFinding()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string installer = "setup_game.sh";
        var path = root.CreateFile($"archive/Game/{installer}", "bad");
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part(installer, "gog")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var adopted = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null,
            importProducts: new HashSet<string> { "11" });
        Assert.Equal(GogArchiveAdoptionStatus.Rejected, Assert.Single(adopted.Items).Status);
        Assert.Single(api.Inventory.ReadImportVerificationIssues(setup.Settings, await setup.Store.LoadOverviewAsync(setup.Settings)));

        File.Delete(path);
        api.RequestPaths.Clear();
        var pending = await api.Inventory.FindPendingVerificationAsync(setup.Store, setup.Settings, setup.Snapshot, null, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, pending.Status);
        Assert.Empty(pending.Sets);
        Assert.Empty(api.Inventory.ReadImportVerificationIssues(setup.Settings, await setup.Store.LoadOverviewAsync(setup.Settings)));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task PendingCheckKeepsARecordedMultipartDlcWithItsProductInASharedFolder()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11"]);
        const string exe = "setup_expansion_1.0.exe";
        const string bin = "setup_expansion_1.0-1.bin";
        var executable = root.CreateFile($"archive/Game/{exe}", "installer");
        var part = root.CreateFile($"archive/Game/{bin}", "original");
        api.AddProduct("11", "Game", ["12"]);
        api.AddProduct("12", "Expansion", [], api.Group("windows", "en", "dlc", "1.0",
            api.Part(exe, "installer"), api.Part(bin, "original")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("12", "Expansion", "Game", "11"));
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api, setup));
        Assert.Equal(2, receipt.Files.Length);

        var manifest = await GogArchiveManifestTests.Save(setup.Store, setup.Settings, setup.Snapshot,
            new GogArchiveAssignment("11", "Game", "Game"));
        api.RequestPaths.Clear();
        var stale = await CheckWithNoPayloadAccess(setup.Snapshot);
        Assert.Equal(GogArchiveLocalStatus.Changed, stale.Status);
        Assert.Empty(stale.Sets);

        var before = await CheckWithNoPayloadAccess(manifest);
        Assert.Equal(GogArchiveLocalStatus.Complete, before.Status);
        Assert.Empty(before.Sets);
        Assert.Equal(receipt.GenerationId, Assert.Single(before.Unchanged).GenerationId);

        File.WriteAllText(part, "modified");
        var after = await CheckWithNoPayloadAccess(manifest);
        Assert.Equal(GogArchiveLocalStatus.Complete, after.Status);
        GogArchiveInstallerReference expected = new("Game", exe);
        Assert.Equal(expected, Assert.Single(after.Sets));
        Assert.Equal(expected, Assert.Single(after.Installers["12"]));
        Assert.False(after.Installers.Contains("11"));
        Assert.Empty(after.Unchanged);

        async Task<GogArchivePendingVerification> CheckWithNoPayloadAccess(GogArchiveManifestSnapshot snapshot)
        {
            using var monitor = new GogArchiveManifestTests.OpenMonitor([executable, part]);
            var pending = await api.Inventory.FindPendingVerificationAsync(setup.Store, setup.Settings, snapshot, null, default);
            Assert.Empty(api.RequestPaths);
            Assert.False(monitor.HasActivity());
            return pending;
        }
    }

    [Fact]
    public async Task PrivateMount_PendingCheckReportsTheNestedVolumeAndKeepsAccessibleSets()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string installer = "setup_game.sh";
        root.CreateFile($"archive/Game/{installer}", "on the archive");
        var nested = root.CreateDirectory("archive", "Game", "Nested");
        var other = root.CreateDirectory("other");
        var foreign = root.CreateFile("other/setup_other.sh", "on another volume");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));

        GogArchiveManifestTests.MountCommand("mount", "--bind", other, nested);
        try
        {
            using var monitor = new GogArchiveManifestTests.OpenMonitor([foreign]);
            var pending = await api.Inventory.FindPendingVerificationAsync(setup.Store, setup.Settings, setup.Snapshot, null, default);
            Assert.Equal(GogArchiveLocalStatus.Partial, pending.Status);
            Assert.Equal(new("Game/Nested", GogArchiveScanGapReason.OtherVolume), Assert.Single(pending.Unscanned));
            Assert.Equal(new("Game", installer), Assert.Single(pending.Sets));
            Assert.Empty(api.RequestPaths);
            Assert.False(monitor.HasActivity());
        }
        finally { GogArchiveManifestTests.MountCommand("umount", nested); }
    }

    [Theory]
    [InlineData("BUCK1.EXE")]
    [InlineData("INSTALL.EXE")]
    public async Task GenericExecutableBesideMultipartInstallerAppearsSeparatelyAndCanBeIgnored(string generic)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string installer = "setup_example_game_1.0.exe";
        const string part = "setup_example_game_1.0-1.bin";
        var payloads = new[] { root.CreateFile($"archive/Example Game/{installer}", "installer"),
            root.CreateFile($"archive/Example Game/{part}", "part"), root.CreateFile($"archive/Example Game/{generic}", "tool") };
        api.AddProduct("11", "Example Game", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(payloads);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Assert.Equal(new[] { installer, part },
            Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == installer).Installer!.Files);
        var separate = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == generic);
        Assert.Equal(new[] { generic }, separate.Installer!.Files);
        Assert.Empty(separate.Products);
        Assert.Null(separate.ReviewProductId);
        Assert.True(GogArchiveManifestStore.CanIgnoreImportRow(separate));

        api.RequestPaths.Clear();
        var saved = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest,
            [separate.Installer.Reference], false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        Assert.Empty(api.RequestPaths);
        var restarted = new GogArchiveManifestStore();
        var next = await api.Inventory.PreviewImportAsync(restarted, setup.Settings);
        Assert.Equal(separate.Installer.Reference, Assert.Single(next.Manifest.IgnoredImports).Reference);
        Assert.Equal(new[] { installer, part }, Assert.Single(next.Rows).Installer!.Files);
        Assert.False(monitor.HasActivity());
    }
}
