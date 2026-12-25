using System.IO.Compression;
using System.Security.Cryptography;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Services.LocalArchive.LocalArchiveFailure;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Fact]
    public async Task F28K09_ZipPartsAreCheckedWithExternalFilesRelativeToTheChosenInstaller()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        LocalGameInstallerTests.MakePe(root, "contents/Game/setup.exe");
        LocalGameInstallerTests.MakePe(root, "contents/Patch/setup.exe");
        root.CreateFile("contents/Game/setup-1.bin", "part one");
        root.CreateFile("contents/Patch/setup-2.bin", "unrelated part");
        var zip = root.GetPath("Archive/bundle.zip");
        ZipFile.CreateFromDirectory(root.GetPath("contents"), zip);
        var second = root.CreateFile("Archive/setup-2.bin", "part two");
        var third = root.CreateFile("Archive/setup-3.bin", "part three");
        var selection = await store.InspectAsync(zip);
        Assert.Equal(2, selection.ZipEntries!.Length);
        var chosen = selection with { ZipEntry = "Game/setup.exe", Platform = LocalInstallPlatform.Windows };
        var partial = await store.InspectCompanionsAsync([third]);
        var request = Request(chosen) with { Companions = partial, ConfirmedParts = true };
        var incomplete = await Assert.ThrowsAsync<LocalArchiveException>(() => store.ImportAsync(request));
        Assert.Equal(MissingPart, incomplete.Failure);
        Assert.Equal("setup-2.bin", incomplete.Subject);
        var result = await store.ImportAsync(request with { Companions = await store.InspectCompanionsAsync([second, third]) });
        var catalog = (await store.CatalogAsync())!;
        var edit = Edit(catalog, result.Product, result.Package);
        var error = await Assert.ThrowsAsync<LocalArchiveException>(() => store.EditAsync(edit with { CompanionSelection = partial }, _ => false));
        Assert.Equal(MissingPart, error.Failure);
        Assert.Equal("setup-2.bin", error.Subject);
        Assert.Equal(catalog.Stamp, (await store.CatalogAsync())!.Stamp);
        Assert.True(File.Exists(zip));
    }

    [Fact]
    public async Task F28H_FreeZipCanMoveFromAssignedGogFolderWithoutIgnore()
    {
        using var root = new TemporaryDirectory();
        var source = Native(root, "contents/install.sh");
        var zip = root.GetPath("archive/Game/installer.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        ZipFile.CreateFromDirectory(Path.GetDirectoryName(source)!, zip);
        var bytes = File.ReadAllBytes(zip);
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [], [new("11", "Game", "Game")]);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var store = TransferStore(root, settings, q, gog);
        var selected = await store.InspectImportAsync(zip);
        Assert.Equal(LocalTransferKind.Gog, selected.Transfer!.Kind);
        var result = await store.ImportAsync(Request(selected) with { TargetFolder = "Game" });
        Assert.False(File.Exists(zip));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(store.ArchiveFolder, "Game", "installer.zip")));
        Assert.Equal("install.sh", Assert.Single((await store.CatalogAsync())!.Index.Products[result.Product].Packages).ZipEntry);
        Assert.Empty((await gog.LoadAsync(settings)).IgnoredImports);
        Assert.Single((await gog.LoadAsync(settings)).Assignments);
    }

    [Fact]
    public async Task F28H_ZipRegistrationKeepsOriginalAndInstallsOfflineWithNestedCompanions()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        root.CreateFile("contents/setup/install.sh", "#!/bin/sh\nset -eu\ntest -f data/adjacent.dat\ntest -f helper.dll\ntest -f payload.tiz\nprintf '#!/bin/sh\\nexit 0\\n' > \"$1/play.sh\"\nchmod +x \"$1/play.sh\"\n");
        root.CreateFile("contents/setup/data/adjacent.dat", "data");
        root.CreateFile("contents/setup/helper.dll", "companion");
        root.CreateFile("contents/setup/payload.tiz", "payload");
        LocalGameInstallerTests.MakePe(root, "contents/other/setup.exe");
        var zip = root.GetPath("Archive", "installer.zip");
        ZipFile.CreateFromDirectory(root.GetPath("contents"), zip);
        var digest = SHA256.HashData(File.ReadAllBytes(zip));
        var stamp = LinuxFileSystemHelper.ReadEntryIdentity(zip);
        var selection = await store.InspectAsync(zip);
        Assert.Null(selection.ZipEntry);
        Assert.Equal(2, selection.ZipEntries!.Length);
        await Fails(InvalidDetails, () => store.ImportAsync(Request(selection)));
        var chosen = selection.ZipEntries.Single(entry => entry.Platform == LocalInstallPlatform.Linux);
        var result = await store.ImportAsync(Request(selection with { ZipEntry = chosen.Path, Platform = chosen.Platform }));
        var catalog = (await new LocalArchiveStore(root.RootPath, store.ArchiveFolder).CatalogAsync())!;
        var package = Assert.Single(catalog.Index.Products[result.Product].Packages);
        Assert.Equal(chosen.Path, package.ZipEntry);
        Assert.Single(catalog.Index.Files);
        var key = new LocalArchivePackageKey(catalog.Manifest.Archive, result.Product, result.Package);
        var extra = root.CreateFile("Archive/external.dat", "additional member");
        var edit = Edit(catalog, result.Product, result.Package);
        var edited = await store.EditAsync(edit with { CompanionSelection = await store.InspectCompanionsAsync([extra]) }, _ => false);
        Assert.Single(edited.Catalog.Index.Products[result.Product].Packages.Single().Companions);
        var offer = await store.PrepareInstallAsync(key, static source => source, default);
        var destination = root.GetPath("Library", "Game");
        string working;
        using (var source = await store.OpenInstallerAsync(offer.Package, null, default))
        {
            Assert.True(source.IsExtracted);
            working = source.Source.Directory.Path;
            Assert.True(File.Exists(Path.Combine(working, "data/adjacent.dat")));
            Assert.Equal("additional member", File.ReadAllText(Path.Combine(working, "external.dat")));
            await new LocalGameInstaller(root.GetPath("Library")).RunAsync(new(source.Source, LocalInstallPlatform.Linux,
                destination, LaunchCommandLineHelper.QuoteIfNeeded(destination), working), _ => { }, default, source);
        }
        Assert.False(Directory.Exists(working));
        Assert.True(File.Exists(Path.Combine(destination, "play.sh")));
        Assert.Equal(stamp, LinuxFileSystemHelper.ReadEntryIdentity(zip));
        Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(zip)));
        Assert.True(File.Exists(extra));
    }

    [Theory]
    [InlineData("../escape.sh")]
    [InlineData("/absolute.sh")]
    [InlineData("Sub/../escape.sh")]
    [InlineData("SETUP.SH")]
    [InlineData("link")]
    public async Task F28H_UnsafeZipEntriesAreRejectedBeforeRegistration(string path)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var zip = root.GetPath("Archive", "unsafe.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("setup.sh").Open())) writer.Write("#!/bin/sh\nexit 0\n");
            var entry = archive.CreateEntry(path);
            if (path == "link") entry.ExternalAttributes = unchecked((int)0xa1ff0000);
            using var contents = new StreamWriter(entry.Open());
            contents.Write("#!/bin/sh\nexit 0\n");
        }
        await Fails(UnsupportedInstaller, () => store.InspectAsync(zip));
        Assert.Null(await store.BrowseAsync());
        Assert.True(File.Exists(zip));
    }

    [Fact]
    public async Task F28H_ZipRejectsCorruptPayloadAndCompanionCollisionsAndCleansCancelledWork()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var zip = root.GetPath("Archive/setup.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("setup.sh", CompressionLevel.NoCompression).Open()))
                writer.Write("#!/bin/sh\nexit 0\n");
            using (var writer = new StreamWriter(archive.CreateEntry("data.dat", CompressionLevel.NoCompression).Open()))
                writer.Write("recognizable payload");
            archive.CreateEntry("Empty/");
        }
        var valid = File.ReadAllBytes(zip);
        var data = root.CreateFile("Archive/Data.dat", "collision");
        var directoryCollision = root.CreateFile("Archive/empty", "directory collision");
        var selection = await store.InspectAsync(zip);
        foreach (var companion in new[] { data, directoryCollision })
            await Fails(TargetExists, async () => await store.ImportAsync(Request(selection) with
                { Companions = await store.InspectCompanionsAsync([companion]), ConfirmedParts = true }));
        var damaged = valid.ToArray();
        var offset = damaged.AsSpan().IndexOf("recognizable payload"u8);
        Assert.True(offset > 0);
        damaged[offset] ^= 1;
        File.WriteAllBytes(zip, damaged);
        selection = await store.InspectAsync(zip);
        await Fails(UnsupportedInstaller, () => store.ImportAsync(Request(selection)));
        Assert.Null(await store.BrowseAsync());

        File.WriteAllBytes(zip, valid);
        selection = await store.InspectAsync(zip);
        var source = LocalArchiveZip.Describe(zip, selection.Entry.Stamp, selection.Platform);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => LocalArchiveZipWork.Extract(root.RootPath, Guid.NewGuid(), source,
            selection.ZipEntry!, cancel.Token, []));
        var work = root.GetPath("State", "LocalInstallerWork");
        Assert.Empty(Directory.GetDirectories(work));
        using var extracted = LocalArchiveZipWork.Extract(root.RootPath, Guid.NewGuid(), source, selection.ZipEntry!, default, []);
        Assert.True(File.Exists(extracted.Source.Path));
        LocalArchiveZipWork.Recover(root.RootPath);
        Assert.Empty(Directory.GetDirectories(work));
        Assert.Equal(valid, File.ReadAllBytes(zip));
    }

    [Fact]
    public async Task F28H_EditCompanionsUpdatesRevisionAndPreservesSharedAndUnassignedFiles()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var exe = LocalGameInstallerTests.MakePe(root, "Archive/Game/setup.exe");
        var bin = root.CreateFile("Archive/Game/setup-1.bin", "part one");
        var dat = root.CreateFile("Archive/Game/extra.dat", "data");
        var dll = root.CreateFile("Archive/Game/extra.dll", "library");
        var tiz = root.CreateFile("Archive/Game/extra.tiz", "companion");
        var initial = await AddAsync(store, exe);
        var catalog = (await store.CatalogAsync())!;
        var edit = Edit(catalog, initial.Product, initial.Package);
        var key = edit.Key;
        var old = await store.PrepareInstallAsync(key, static source => source, default);
        var selection = await store.InspectCompanionsAsync([bin, dat, dll, tiz]);
        await Fails(ActiveInstallation, () => store.EditAsync(edit with { CompanionSelection = selection }, _ => true));
        var changed = await store.EditAsync(edit with { CompanionSelection = selection }, _ => false);
        Assert.Equal(4, changed.Catalog.Index.Products[initial.Product].Packages.Single().Companions.Length);
        var current = await store.PrepareInstallAsync(key, static source => source, default);
        Assert.NotEqual(old.Package.Revision, current.Package.Revision);
        await Fails(DifferentPackage, () => store.OpenInstallerAsync(old.Package, null, default));
        var patch = Native(root, "Archive/Game/patch.sh");
        var patchResult = await store.ImportAsync(Request(await store.InspectAsync(patch)) with
        { Type = LocalArchivePackageType.Patch, Companions = await store.InspectCompanionsAsync([dat]), ConfirmedParts = true });
        catalog = (await store.CatalogAsync())!;
        edit = Edit(catalog, initial.Product, initial.Package);
        await Fails(MissingPart, () => store.EditAsync(edit with
        { CompanionSelection = selection.Where(part => part.Path != "Game/setup-1.bin").ToArray(), ConfirmedParts = true }, _ => false));
        var final = await store.EditAsync(edit with { CompanionSelection = selection.Where(part => part.Path != "Game/extra.dat" && part.Path != "Game/extra.dll").ToArray(), ConfirmedParts = true }, _ => false);
        Assert.True(File.Exists(dat));
        Assert.True(File.Exists(dll));
        Assert.True(final.Catalog.Index.Files.ContainsKey("Game/extra.dat"));
        Assert.False(final.Catalog.Index.Files.ContainsKey("Game/extra.dll"));
        Assert.Equal(1, final.Catalog.Index.Consumers["Game/extra.dat"]);
        Assert.Equal(patchResult.Package, final.Catalog.Index.Products[patchResult.Product].Packages.Single().Id);
    }

    [Fact]
    public async Task F28H_AdditionalPackagesCanBeGroupedReassignedAndDetachedAfterImport()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var patch = await AddAsync(store, Native(root, "Archive/patch.sh"), "Patch", type: LocalArchivePackageType.Patch);
        var a = await AddAsync(store, Native(root, "Archive/base-a.sh"), "Base A");
        var b = await AddAsync(store, Native(root, "Archive/base-b.sh"), "Base B");
        var catalog = (await store.CatalogAsync())!;
        var linkA = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Local, catalog.Manifest.Archive, a.Product.ToString("N"), "Base A")!;
        var linkB = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Local, catalog.Manifest.Archive, b.Product.ToString("N"), "Base B")!;
        var edit = Edit(catalog, patch.Product, patch.Package);
        var grouped = await store.EditAsync(edit with { GameLink = linkA }, _ => false);
        Assert.Equal(a.Product, grouped.Product);
        Assert.False(grouped.Catalog.Index.Products.ContainsKey(patch.Product));
        var source = await store.PrepareInstallAsync(new(catalog.Manifest.Archive, a.Product, a.Package), x => x, default);
        var member = Assert.Single(await store.PrepareFamilyAsync(source.Package.Key, default));
        Assert.Equal(patch.Package, member.Source.Key.Package);
        var reassigned = await store.EditAsync(Edit(grouped.Catalog, a.Product, patch.Package) with { GameLink = linkB }, _ => false);
        Assert.Equal(b.Product, reassigned.Product);
        Assert.Empty(await store.PrepareFamilyAsync(source.Package.Key, default));
        var detached = await store.EditAsync(Edit(reassigned.Catalog, b.Product, patch.Package) with { GameLink = null }, _ => false);
        Assert.NotEqual(b.Product, detached.Product);
        Assert.Equal(patch.Package, detached.Catalog.Index.Products[detached.Product].Packages.Single().Id);
        Assert.Empty(await store.PrepareFamilyAsync(new(catalog.Manifest.Archive, b.Product, b.Package), default));
        Assert.Equal(catalog.Manifest.Files, detached.Catalog.Manifest.Files);
    }

    [Fact]
    public async Task F28H_FamilyQueueRequiresDurableBaseAndContinuesOnlyFailedComponent()
    {
        using var root = new TemporaryDirectory();
        var digest = new string('A', 64);
        var archive = Guid.NewGuid();
        var product = Guid.NewGuid();
        LocalArchivePackageRef Source() => new(new(archive, product, Guid.NewGuid()), digest);
        var baseSource = Source();
        var family = new[] { new LocalArchiveFamilyStep(Source(), "Expansion", "1", "en"), new LocalArchiveFamilyStep(Source(), "Patch", "2", "en") };
        var plan = new LocalArchiveInstallPlan(1, baseSource, "Game", "1", "games", "Library/Game", "Library", digest,
            false, null, null, null, null, digest, null, null, null, Family: family);
        var jobId = Guid.NewGuid();
        var manager = new DownloadManagerService(root.GetPath("queue.json"), new RecordingErrorService(), TimeProvider.System);
        var order = new List<string>();
        var failed = false;
        try
        {
            manager.Start(new DownloadSettings(), (execution, _) =>
            {
                var job = execution.Job;
                Assert.True(execution.BeginInstallation());
                Assert.True(manager.CheckpointLocalArchive(job.Id, LocalArchiveInstallPhase.Started));
                if (job.LocalArchive!.Phase == LocalArchiveInstallPhase.Ready)
                {
                    order.Add("Main");
                    Assert.True(manager.CheckpointLocalArchive(job.Id, LocalArchiveInstallPhase.ChooseStart, digest));
                    Assert.True(manager.CheckpointLocalArchive(job.Id, LocalArchiveInstallPhase.SavePending, start: "play.sh", startIdentity: digest));
                    manager.SetPublishedInstallations([], localArchive: [new(job.ItemId, DownloadStore.Local, product.ToString("N"), digest, "linux",
                        Receipt: plan.Receipt(job.Id), ArchiveGeneration: baseSource.Key.Package.ToString("N"))]);
                    return Task.FromResult(new DownloadOutcome(DownloadState.RepairRequired, DownloadReason.SavePending, PayloadReady: true));
                }
                var step = job.LocalArchive.NextFamilyStep!;
                order.Add(step.Name);
                if (step.Name == "Patch" && !failed)
                {
                    failed = true;
                    Assert.True(manager.CompleteLocalAdditional(job.Id, DownloadReason.LocalAdditionalFailed, 1));
                    return Task.FromResult(new DownloadOutcome(DownloadState.RepairRequired, DownloadReason.LocalAdditionalFailed, PayloadReady: true));
                }
                Assert.True(manager.CompleteLocalAdditional(job.Id, DownloadReason.None));
                return Task.FromResult(new DownloadOutcome(DownloadState.Completed, PayloadReady: true));
            });
            Assert.True(manager.EnqueueLocalArchive(jobId, "item", "linux", plan));
            var failure = await WaitState(DownloadState.RepairRequired, DownloadReason.LocalAdditionalFailed);
            Assert.Equal(LocalArchiveInstallPhase.Applied, failure.LocalArchive!.Family![0].Phase);
            Assert.Equal(LocalArchiveInstallPhase.Failed, failure.LocalArchive.Family[1].Phase);
            Assert.True(manager.ContinueLocalArchive(jobId, end: false));
            var completed = await WaitState(DownloadState.Completed, DownloadReason.None);
            Assert.All(completed.LocalArchive!.Family!, step => Assert.Equal(LocalArchiveInstallPhase.Applied, step.Phase));
            Assert.Equal(new[] { "Main", "Expansion", "Patch", "Patch" }, order);
        }
        finally { await manager.StopAsync(); manager.Release(); }

        async Task<DownloadJob> WaitState(DownloadState state, DownloadReason reason)
        {
            for (var i = 0; i < 200; i++)
            {
                if (manager.Snapshot().Single().Job is { } job && job.State == state && job.Reason == reason) return job;
                await Task.Delay(20);
            }
            var actual = manager.Snapshot().Single().Job;
            throw new InvalidOperationException($"Family queue reached {actual.State}, {actual.Reason}; expected {state}, {reason}. Steps: {string.Join(", ", order)}");
        }
    }

    [Fact]
    public async Task F28H_RestartRetainsAppliedStepsAndDoesNotRepeatAnUncertainInstaller()
    {
        using var root = new TemporaryDirectory();
        var digest = new string('B', 64);
        var archive = Guid.NewGuid();
        var product = Guid.NewGuid();
        LocalArchivePackageRef Source() => new(new(archive, product, Guid.NewGuid()), digest);
        LocalArchiveFamilyStep[] steps = [new(Source(), "First", null, null, LocalArchiveInstallPhase.Applied),
            new(Source(), "Interrupted", null, null, LocalArchiveInstallPhase.Started), new(Source(), "Later", null, null)];
        var plan = new LocalArchiveInstallPlan(1, Source(), "Game", null, "games", "Library/Game", "Library", digest,
            false, null, null, null, null, digest, null, null, null, Phase: LocalArchiveInstallPhase.Applied,
            TargetIdentity: digest, Start: "play.sh", StartIdentity: digest, Family: steps);
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Local, DownloadKind.Installation, digest, false, true, true,
            DownloadState.Installing, PayloadReady: true, Platform: "linux", LocalArchive: plan);
        var path = root.GetPath("queue.json");
        using (var queue = new DownloadQueueStore(path)) { queue.Load(); queue.Save([job]); }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        try
        {
            manager.Start(new DownloadSettings(), (_, _) => throw new InvalidOperationException("Uncertain installer must not restart."));
            var recovered = Assert.Single(manager.Snapshot()).Job;
            Assert.Equal(DownloadState.RepairRequired, recovered.State);
            Assert.Equal(DownloadReason.LocalInstallationUncertain, recovered.Reason);
            Assert.Equal(LocalArchiveInstallPhase.Applied, recovered.LocalArchive!.Family![0].Phase);
            Assert.Equal(LocalArchiveInstallPhase.Uncertain, recovered.LocalArchive.Family[1].Phase);
            Assert.True(manager.IsLocalArchivePackageInUse(steps[2].Source.Key));
            Assert.False(manager.ContinueLocalArchive(job.Id, end: false));
            Assert.True(manager.ContinueLocalArchive(job.Id, end: true));
            Assert.False(manager.IsLocalArchivePackageInUse(steps[2].Source.Key));
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }
}
