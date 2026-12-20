using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Fact]
    public async Task Removal_LocalMissingDirectoryRetiresOnlyRegistration()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/obsolete/old.sh");
        var added = await AddAsync(store, path);
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        var catalog = (await store.CatalogAsync())!;
        await using var q = new RemovalQueue(root.RootPath, new());
        var key = Key(catalog, added);
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.True(plan.RegistrationOnly, plan.Block.ToString());
        Assert.Equal(None, (await store.RemoveAsync(catalog, key, plan, q.Manager, () => true)).Block);
        Assert.Empty((await store.BrowseAsync())!.Products);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    private static LocalArchivePackageKey Key(LocalArchiveCatalog catalog, LocalArchiveImportResult added) =>
        new(catalog.Manifest.Archive, added.Product, added.Package);

    private static async Task Remove(LocalArchiveStore store, RemovalQueue queue, LocalArchiveImportResult added)
    {
        var catalog = (await store.CatalogAsync())!;
        var key = Key(catalog, added);
        var plan = await store.PrepareRemovalAsync(catalog, key, queue.Manager);
        Assert.Equal(None, plan.Block);
        var removed = await store.RemoveAsync(catalog, key, plan, queue.Manager, () => true);
        Assert.Equal(None, removed.Block);
        Assert.NotNull(removed.Catalog);
    }

    [Fact]
    public async Task SharedRootLocalPackageRemainsInstallableAndRemovableAfterSettingsReload()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = Retromind.Services.Stores.GameArchiveConfiguration.Confirm(new(), "Spielearchiv", root.RootPath, true);
        var store = new LocalArchiveStore(root.RootPath, sharedSettings: settings);
        var file = root.CreateFile("Spielearchiv/Lokal/Strategy/setup.sh", "#!/bin/sh\n# Makeself fixture\nprintf '#!/bin/sh\\nexit 0\\n' > \"$1/play.sh\"\nchmod +x \"$1/play.sh\"\n");
        var added = await AddAsync(store, file);
        settings = JsonSerializer.Deserialize<Retromind.Models.DownloadSettings>(JsonSerializer.Serialize(settings))!;
        store = new LocalArchiveStore(root.RootPath, sharedSettings: settings);
        var catalog = (await store.CatalogAsync())!;
        var source = await store.PrepareInstallAsync(Key(catalog, added), value => value, default);
        var destination = root.GetPath("Library/Installed");
        using (var verified = await store.OpenInstallerAsync(source.Package, null, default))
        {
            verified.Verify();
            await new LocalGameInstaller(root.GetPath("Library")).RunAsync(new(verified.Source, LocalInstallPlatform.Linux,
                destination, LaunchCommandLineHelper.QuoteIfNeeded(destination), null), _ => { }, default, verified);
        }
        Assert.True(File.Exists(Path.Combine(destination, "play.sh")));
        var otherProvider = root.CreateFile("Spielearchiv/GOG/Strategy/setup.sh", "other provider");
        var thirdProvider = root.CreateFile("Spielearchiv/itch.io/Strategy/setup.sh", "third provider");
        await using var q = new RemovalQueue(root.RootPath, settings);
        await Remove(store, q, added);
        Assert.False(File.Exists(file));
        Assert.Empty((await store.BrowseAsync())!.Products);
        Assert.Equal("other provider", File.ReadAllText(otherProvider));
        Assert.Equal("third provider", File.ReadAllText(thirdProvider));
    }

    [Fact]
    public async Task Removal_LocalLifecyclePreservesPatchOnlyProductsAndSharedFiles()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var old = LocalGameInstallerTests.MakePe(root, "Archive/older/setup.exe");
        var next = LocalGameInstallerTests.MakePe(root, "Archive/newer/setup.exe");
        var common = root.CreateFile("Archive/data/shared.bin", "shared");
        var patch = Native(root, "Archive/patch.sh");
        var expansion = Native(root, "Archive/expansion.sh");
        var other = Native(root, "Archive/extra.sh");
        var foreign = root.CreateFile("Archive/data/manual.pdf", "foreign");
        var one = await store.ImportAsync(Request(await store.InspectAsync(old)) with
        { Companions = await store.InspectCompanionsAsync([common]), Version = "1.0" });
        var two = await store.ImportAsync(Request(await store.InspectAsync(next), one.Product) with
        { Companions = await store.InspectCompanionsAsync([common]), Version = "1.2" });
        var patchId = await AddAsync(store, patch, version: "1.3", product: one.Product, type: LocalArchivePackageType.Patch);
        var expansionId = await AddAsync(store, expansion, product: one.Product, type: LocalArchivePackageType.Expansion);
        var otherId = await AddAsync(store, other, product: one.Product, type: LocalArchivePackageType.Other);
        var installed = root.CreateFile("Library/Installed/start.sh", "unchanged");
        await using var q = new RemovalQueue(root.RootPath, new());
        using (var opens = new GogArchiveManifestTests.OpenMonitor([old, next, common, patch, expansion, other]))
        {
            await Remove(store, q, one);
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(common));
            await Remove(store, q, two);
            Assert.False(File.Exists(next));
            Assert.False(File.Exists(common));
            Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        }
        store = new LocalArchiveStore(root.RootPath, store.ArchiveFolder);
        var catalog = (await store.CatalogAsync())!;
        Assert.Equal(3, Assert.Single(catalog.Manifest.Products).Packages.Length);
        Assert.DoesNotContain(catalog.Manifest.Products[0].Packages, part => part.Type == LocalArchivePackageType.MainGame);
        var patchKey = Key(catalog, patchId);
        var current = catalog.Index.Products[patchId.Product];
        var edited = await store.EditAsync(new(patchKey, current, current.Packages.Single(part => part.Id == patchId.Package),
            current.Id, current.Title, "Updated patch", LocalArchivePackageType.Patch, "1.3b", null), _ => false);
        var source = await store.PrepareInstallAsync(patchKey, value => value, default, additional: true);
        using (var verified = await store.OpenInstallerAsync(source.Package, null, default, additional: true))
            verified.Verify();
        Assert.Equal("1.3b", source.Version);
        var newId = await AddAsync(store, Native(root, "Archive/return.sh"), product: one.Product);
        await Remove(store, q, patchId);
        await Remove(store, q, expansionId);
        await Remove(store, q, otherId);
        await Remove(store, q, newId);
        Assert.Empty((await store.BrowseAsync())!.Products);
        Assert.Equal("unchanged", File.ReadAllText(installed));
        Assert.Equal("foreign", File.ReadAllText(foreign));
        var patchOnly = await AddAsync(store, Native(root, "Archive/standalone-patch.sh"), type: LocalArchivePackageType.Patch);
        Assert.Equal(LocalArchivePackageType.Patch, Assert.Single(Assert.Single((await store.BrowseAsync())!.Products).Packages).Type);
        await Remove(store, q, patchOnly);
        Assert.Empty((await store.BrowseAsync())!.Products);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("replace")]
    [InlineData("hardlink")]
    [InlineData("symlink")]
    [InlineData("changed-assignment")]
    [InlineData("new-shared-reference")]
    public async Task Removal_LocalRejectsChangesAfterConfirmation(string scenario)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/target.sh");
        var added = await AddAsync(store, path);
        var catalog = (await store.CatalogAsync())!;
        var key = Key(catalog, added);
        await using var q = new RemovalQueue(root.RootPath, new());
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.Equal(None, plan.Block);
        switch (scenario)
        {
            case "content": File.AppendAllText(path, "# modified\n"); break;
            case "replace": File.Move(path, path + ".original"); File.WriteAllText(path, "foreign"); break;
            case "hardlink":
                using (var ln = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { path, path + ".link" } })!)
                { await ln.WaitForExitAsync(); Assert.Equal(0, ln.ExitCode); }
                break;
            case "symlink": File.Move(path, path + ".original"); File.CreateSymbolicLink(path, path + ".original"); break;
            case "changed-assignment":
                var product = catalog.Index.Products[key.Product];
                await store.EditAsync(new(key, product, product.Packages[0], product.Id, product.Title, "Changed",
                    LocalArchivePackageType.Patch, null, null), _ => false);
                break;
            case "new-shared-reference":
                var another = Native(root, "Archive/another.sh");
                await store.ImportAsync(Request(await store.InspectAsync(another)) with
                    { Companions = await store.InspectCompanionsAsync([path]) });
                break;
        }
        var result = await store.RemoveAsync(catalog, key, plan, q.Manager, () => true);
        Assert.NotEqual(None, result.Block);
        Assert.True(File.Exists(path));
        Assert.Null((await store.BrowseAsync())!.Removal);
    }

    [Theory]
    [InlineData("JournalPublished")]
    [InlineData("Move")]
    [InlineData("Moved")]
    [InlineData("Captured")]
    [InlineData("Prepared")]
    [InlineData("Removed")]
    [InlineData("ManifestCommitted")]
    public async Task Removal_LocalResumesInFreshProcess(string boundary)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/setup.sh");
        var companion = root.CreateFile("Archive/other/data.bin", "data");
        var foreign = root.CreateFile("Archive/manual.txt", "keep");
        var added = await store.ImportAsync(Request(await store.InspectAsync(path)) with
            { Companions = await store.InspectCompanionsAsync([companion]) });
        var mode = "removal-" + boundary;
        var process = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(LocalArchiveStoreTests).Assembly.Location, "--local-archive-probe", root.RootPath, store.ArchiveFolder, mode })
            process.ArgumentList.Add(arg);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(process, TimeSpan.FromSeconds(30));
        Assert.True(code == 75, $"{code}: {stdout} {stderr}");
        store = new LocalArchiveStore(root.RootPath, store.ArchiveFolder);
        if (boundary == "ManifestCommitted")
        {
            var journal = Path.Combine(store.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, ArchiveManifestJournal.Name);
            Assert.True(File.Exists(journal));
            var committed = (await store.BrowseAsync())!;
            Assert.Null(committed.Removal);
            Assert.Empty(committed.Products);
            Assert.False(File.Exists(path));
            Assert.False(File.Exists(companion));
            await AddAsync(store, Native(root, "Archive/new.sh"));
            Assert.False(File.Exists(journal));
            Assert.Single((await store.BrowseAsync())!.Products);
            Assert.True(File.Exists(foreign));
            return;
        }
        Assert.NotNull((await store.BrowseAsync())!.Removal);
        Assert.True(File.Exists(foreign));
        await using var q = new RemovalQueue(root.RootPath, new());
        using var monitor = new GogArchiveManifestTests.OpenMonitor(new[] { path, companion }.Where(File.Exists));
        await Remove(store, q, added);
        Assert.Empty((await store.BrowseAsync())!.Products);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(companion));
        Assert.Empty(Directory.GetDirectories(store.ArchiveFolder, ".retromind-removal-*"));
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removal_LocalSeparateJournalNeverOverwritesAnIndependentManifestOrAcceptsCorruption(bool corrupt)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/setup.sh");
        var other = Native(root, "Archive/other.sh");
        var added = await AddAsync(store, path);
        await AddAsync(store, other, "Other");
        await using var q = new RemovalQueue(root.RootPath, new());
        var catalog = (await store.CatalogAsync())!;
        var key = Key(catalog, added);
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        var manifestPath = ManifestPath(store);
        var before = File.ReadAllBytes(manifestPath);
        Assert.NotEqual(None, (await store.RemoveAsync(catalog, key, plan, q.Manager, () => true, (step, _) =>
        { if (step == RemovalEvent.JournalPublished) throw new IOException("Interrupted before move"); })).Block);
        Assert.Equal(before, File.ReadAllBytes(manifestPath));
        var journal = Path.Combine(Path.GetDirectoryName(manifestPath)!, ArchiveManifestJournal.Name);
        Assert.True(File.Exists(journal));
        if (corrupt) File.WriteAllText(journal, "{}");
        else File.AppendAllText(manifestPath, "\n");
        var changed = File.ReadAllBytes(manifestPath);
        await Assert.ThrowsAsync<LocalArchiveException>(() => new LocalArchiveStore(root.RootPath, store.ArchiveFolder).BrowseAsync());
        Assert.NotEqual(None, (await store.RemoveAsync(catalog, key, plan, q.Manager, () => true)).Block);
        Assert.Equal(changed, File.ReadAllBytes(manifestPath));
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task Removal_LegacyLocalManifestSetsTheNewWriterBoundaryBeforePublishingTheJournal()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/legacy.sh");
        var added = await AddAsync(store, path);
        var manifest = (await store.BrowseAsync())!;
        var manifestPath = ManifestPath(store);
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(manifest with { Version = 1 }, LocalArchiveManifest.Json));
        await using var q = new RemovalQueue(root.RootPath, new());
        var catalog = (await store.CatalogAsync())!;
        var key = Key(catalog, added);
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.NotEqual(None, (await store.RemoveAsync(catalog, key, plan, q.Manager, () => true, (step, _) =>
        {
            if (step != RemovalEvent.JournalPublished) return;
            var stored = System.Text.Json.JsonSerializer.Deserialize<LocalArchiveManifest>(File.ReadAllText(manifestPath), LocalArchiveManifest.Json)!;
            Assert.Equal(LocalArchiveManifest.CurrentVersion, stored.Version);
            Assert.Null(stored.Removal);
            Assert.True(File.Exists(path));
            throw new IOException("Interrupted before move");
        })).Block);
        await Remove(new LocalArchiveStore(root.RootPath, store.ArchiveFolder), q, added);
        Assert.False(File.Exists(path));
    }

    private static async Task<int> RemovalProbe(LocalArchiveStore store, string profile, string mode)
    {
        var catalog = (await store.CatalogAsync())!;
        var product = Assert.Single(catalog.Manifest.Products);
        var key = new LocalArchivePackageKey(catalog.Manifest.Archive, product.Id, Assert.Single(product.Packages).Id);
        await using var q = new RemovalQueue(profile, new());
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.Equal(None, plan.Block);
        await store.RemoveAsync(catalog, key, plan, q.Manager, () => true, (step, _) =>
        {
            if (mode == "removal-" + step) Environment.Exit(75);
        });
        return 2;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_LocalNativeAndArchiveQueueSourcesBlockOnlyRequiredPackages(bool native)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/patch.sh");
        var first = await AddAsync(store, path, type: LocalArchivePackageType.Patch);
        var second = await AddAsync(store, Native(root, "Archive/other.sh"), product: first.Product);
        var catalog = (await store.CatalogAsync())!;
        var source = await store.PrepareInstallAsync(Key(catalog, first), value => value, default, additional: true);
        var hash = new string('A', 64);
        using var external = LocalAdditionalSource.Capture(path);
        var plan = new LocalArchiveInstallPlan(2, native ? null : source.Package, "Game", null, "games", "Library/Game",
            "Library/Game", hash, true, hash, null, null, null, hash, null, null, null, Additional: true,
            External: native ? new(path, external.Revision, external.Identities) : null, ComponentName: "Patch");
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Local, DownloadKind.Installation, plan.Revision,
            false, true, true, DownloadState.Paused, PayloadReady: true, Platform: "linux", LocalArchive: plan);
        Assert.True(DownloadQueueStore.IsValid(job));
        using (var queue = new DownloadQueueStore(root.GetPath("queue", "queue.json")))
        {
            queue.Load();
            queue.Save([job], isPaused: true);
        }
        await using (var q = new RemovalQueue(root.RootPath, new()))
        {
            var blocked = await store.PrepareRemovalAsync(catalog, Key(catalog, first), q.Manager);
            Assert.Equal(InUse, blocked.Block);
            Assert.Equal(ArchiveUse.Paused, blocked.Use);
            Assert.Equal(None, (await store.PrepareRemovalAsync(catalog, Key(catalog, second), q.Manager)).Block);
        }
        using (var queue = new DownloadQueueStore(root.GetPath("queue", "queue.json")))
        {
            queue.Load();
            queue.Save([job with { State = DownloadState.Completed, InstallRequested = false, OverrideWindow = false,
                LocalArchive = plan with { Phase = LocalArchiveInstallPhase.Applied } }]);
        }
        await using var completed = new RemovalQueue(root.RootPath, new());
        await Remove(store, completed, first);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(root.GetPath("Archive/other.sh")));
    }

    [Fact]
    public async Task Removal_LocalUnacknowledgedUnlinkReturnsSurvivingPartWithoutInventingSuccess()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/setup.sh");
        var companion = root.CreateFile("Archive/companion.bin", "data");
        var added = await store.ImportAsync(Request(await store.InspectAsync(path)) with
            { Companions = await store.InspectCompanionsAsync([companion]) });
        await using var q = new RemovalQueue(root.RootPath, new());
        var catalog = (await store.CatalogAsync())!;
        var key = Key(catalog, added);
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        await store.RemoveAsync(catalog, key, plan, q.Manager, () => true, (step, _) =>
        { if (step == RemovalEvent.Unlinked) throw new IOException("Lost unlink acknowledgement"); });
        catalog = (await store.CatalogAsync())!;
        var uncertain = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.Equal(Uncertain, uncertain.Block);
        Assert.True(uncertain.CanReturn);
        Assert.Equal(Uncertain, (await store.RemoveAsync(catalog, key, uncertain, q.Manager, () => true)).Block);
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(companion));
        var final = (await store.BrowseAsync())!;
        Assert.Null(final.Removal);
        Assert.Single(Assert.Single(final.Products).Packages);
    }

    [Fact]
    public async Task Removal_LocalFailedFinalManifestWriteCanFinishWithoutFurtherPayloadSteps()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/install.sh");
        var added = await AddAsync(store, path);
        var catalog = (await store.CatalogAsync())!;
        var key = Key(catalog, added);
        await using var q = new RemovalQueue(root.RootPath, new());
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        var failing = new LocalArchiveStore(root.RootPath, store.ArchiveFolder, () =>
        {
            if (!File.Exists(path) && !Directory.GetDirectories(store.ArchiveFolder, ".retromind-removal-*").Any())
                throw new IOException("Synthetic storage failure at final manifest publication.");
        });
        Assert.NotEqual(None, (await failing.RemoveAsync(catalog, key, plan, q.Manager, () => true)).Block);
        Assert.False(File.Exists(path));
        catalog = (await store.CatalogAsync())!;
        Assert.Equal(RemovalPhase.Metadata, catalog.Manifest.Removal!.Progress.Phase);
        var completion = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.True(completion.MetadataOnly);
        Assert.Equal(None, (await store.RemoveAsync(catalog, key, completion, q.Manager, () => true,
            (step, _) => Assert.Equal(RemovalEvent.ManifestCommitted, step))).Block);
        Assert.Empty((await store.BrowseAsync())!.Products);
    }

    [Fact]
    public async Task Removal_LocalFullySharedAndMissingMembersRemainExplicit()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var one = Native(root, "Archive/one.sh");
        var two = Native(root, "Archive/two.sh");
        var missing = root.CreateFile("Archive/lost.bin", "lost");
        var first = await store.ImportAsync(Request(await store.InspectAsync(one)) with
            { Companions = await store.InspectCompanionsAsync([missing]) });
        await store.ImportAsync(Request(await store.InspectAsync(two)) with
            { Companions = await store.InspectCompanionsAsync([one, missing]) });
        var catalog = (await store.CatalogAsync())!;
        await using var q = new RemovalQueue(root.RootPath, new());
        var plan = await store.PrepareRemovalAsync(catalog, Key(catalog, first), q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.Equal(0, plan.ExpectedBytes);
        Assert.All(plan.Files, file => Assert.True(file.Shared));
        await Remove(store, q, first);
        Assert.True(File.Exists(one));
        Assert.True(File.Exists(missing));
        File.Delete(missing);
        catalog = (await store.CatalogAsync())!;
        var product = Assert.Single(catalog.Manifest.Products);
        var key = new LocalArchivePackageKey(catalog.Manifest.Archive, product.Id, Assert.Single(product.Packages).Id);
        plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.Contains(plan.Files, file => file.State == ArchiveFileState.Missing);
        Assert.Equal(None, (await store.RemoveAsync(catalog, key, plan, q.Manager, () => true)).Block);
        Assert.False(File.Exists(one));
        Assert.False(File.Exists(two));
    }

    [Fact]
    public async Task PrivateMount_RemovalLocalConfirmsChangedMountAndRejectsCopiedMetadata()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var original = root.CreateDirectory("Original");
        var foreign = root.CreateDirectory("Foreign");
        var mount = root.CreateDirectory("Archive");
        var spare = root.CreateDirectory("Spare");
        var attached = false;
        var spareAttached = false;
        try
        {
            Bind(original);
            var store = new LocalArchiveStore(root.RootPath, mount);
            var added = await AddAsync(store, Native(root, "Archive/patch.sh"), type: LocalArchivePackageType.Patch);
            var catalog = (await store.CatalogAsync())!;
            await using var q = new RemovalQueue(root.RootPath, new());
            var key = Key(catalog, added);
            var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
            var oldMount = LinuxFileSystemHelper.ReadEntryIdentity(mount)!.Value.MountId;
            await store.RemoveAsync(catalog, key, plan, q.Manager, () => true, (step, _) =>
                { if (step == RemovalEvent.Prepared) throw new IOException("Interrupted"); });
            Assert.NotNull((await store.BrowseAsync())!.Removal);
            Unbind();
            var metadata = Directory.CreateDirectory(Path.Combine(foreign, LocalArchiveManifest.MetadataDirectory)).FullName;
            foreach (var file in Directory.GetFiles(Path.Combine(original, LocalArchiveManifest.MetadataDirectory)))
                File.Copy(file, Path.Combine(metadata, Path.GetFileName(file)));
            Bind(foreign);
            Assert.NotEqual(None, (await store.PrepareRemovalAsync(catalog, key, q.Manager)).Block);
            Unbind();
            GogArchiveManifestTests.MountCommand("mount", "--bind", spare, spare);
            spareAttached = true;
            Bind(original);
            Assert.NotEqual(oldMount, LinuxFileSystemHelper.ReadEntryIdentity(mount)!.Value.MountId);
            await Remove(store, q, added);
            Assert.Empty((await store.BrowseAsync())!.Products);
        }
        finally
        {
            if (attached) Unbind();
            if (spareAttached) GogArchiveManifestTests.MountCommand("umount", spare);
        }
        void Bind(string path) { GogArchiveManifestTests.MountCommand("mount", "--bind", path, mount); attached = true; }
        void Unbind() { GogArchiveManifestTests.MountCommand("umount", mount); attached = false; }
    }

    [Fact]
    public async Task Removal_LocalViewUsesSingleConfirmationForUnknownVersionAndPatchOnlyRegistration()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/patch.sh");
        await AddAsync(store, path, type: LocalArchivePackageType.Patch);
        await using var q = new RemovalQueue(root.RootPath, new());
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var confirmations = new List<GogArchiveInventoryViewModel.RemovalPrompt>();
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => new(), () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException(), removalQueue: q.Manager, confirmDeletion: prompt =>
            { confirmations.Add(prompt); return Task.FromResult(confirmations.Count == 2); });
        vm.ConfigureLocalArchive(() => store, (_, _) => Task.FromResult<LocalArchiveEditResult?>(null), null, _ => Task.CompletedTask);
        await vm.LoadLocalArchiveAsync();
        await vm.RemovalReady;
        Assert.True(vm.ShowLocalDetails);
        Assert.True(vm.ShowLocalAdditional);
        Assert.False(vm.ShowLocalInstall);
        Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
        await vm.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.True(File.Exists(path));
        await vm.RemovalReady;
        await vm.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.Equal(2, confirmations.Count);
        Assert.False(File.Exists(path));
        Assert.Empty(vm.GameArchiveRows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_LocalViewSelectionOrFilterChangeCancelsOutstandingConfirmation(bool filter)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var firstPath = Native(root, "Archive/first.sh");
        var secondPath = Native(root, "Archive/second.sh");
        var first = await AddAsync(store, firstPath, "First");
        var second = await AddAsync(store, secondPath, "Second");
        await using var q = new RemovalQueue(root.RootPath, new());
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => new(), () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException(), removalQueue: q.Manager, confirmDeletion: _ => { prompts++; return confirmation.Task; });
        vm.ConfigureLocalArchive(() => store, (_, _) => Task.FromResult<LocalArchiveEditResult?>(null), null, _ => Task.CompletedTask);
        await vm.LoadLocalArchiveAsync();
        vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Id == first.Product.ToString("N"));
        await vm.RemovalReady;
        var removal = vm.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.False(vm.RemoveReviewedInstaller.CanExecute(null));
        await vm.RemoveReviewedInstaller.ExecuteAsync(null);
        if (filter) vm.TitleSearch = "Second";
        else vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Id == second.Product.ToString("N"));
        confirmation.SetResult(true);
        await removal;
        await vm.RemovalReady;
        Assert.Equal(1, prompts);
        Assert.True(File.Exists(firstPath));
        Assert.True(File.Exists(secondPath));
        Assert.Null((await store.BrowseAsync())!.Removal);
    }
}
