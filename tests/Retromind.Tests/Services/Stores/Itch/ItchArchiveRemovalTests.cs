using System.Text.Json;
using System.Diagnostics;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed partial class ItchArchiveStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_ItchMissingPackageDirectoryRetiresOnlyManifestRegistration(bool inPlace)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var source = CreateZip(root.CreateDirectory(inPlace ? "archive/manual" : "outside"), "old", "old.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, source)), settings);
        var selected = Assert.Single(store.List(settings));
        var folder = Path.GetDirectoryName(root.GetPath("archive", selected.Receipt.PackagePath))!;
        var foreign = root.CreateFile("archive/keep.txt", "keep");
        Directory.Delete(folder, recursive: true);
        selected = Assert.Single(store.List(settings));
        await using var q = new RemovalQueue(root.RootPath, settings);
        var plan = await store.PrepareRemovalAsync(settings, selected, q.Manager);
        Assert.True(plan.RegistrationOnly, plan.Block.ToString());
        Assert.Equal(None, (await store.RemoveAsync(settings, selected, plan, q.Manager, () => true)).Block);
        Assert.Empty(store.List(settings));
        Assert.False(Directory.Exists(folder));
        Assert.Equal("keep", File.ReadAllText(foreign));
    }

    [Fact]
    public async Task SharedRootItchPackageCanBeImportedInstalledAndRemovedOffline()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = GameArchiveConfiguration.Confirm(new(), "Spielearchiv", root.RootPath, true);
        var store = new ItchArchiveStore(root.RootPath);
        var target = store.Current(settings);
        var path = CreateZip(root.CreateDirectory("Spielearchiv/itch.io/Collection"), "fixture", "game.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        settings = JsonSerializer.Deserialize<DownloadSettings>(JsonSerializer.Serialize(settings))!;
        var entry = Assert.Single(store.List(settings));
        root.CreateDirectory("Library");
        var installPlan = ItchDownloadPlan.Create(root.RootPath,
            new(42, Guid.NewGuid(), new(17, null, "package", 0, null, true, false, ItchUploadStatus.Ready), "linux"), null);
        var installation = new ItchInstallation(root.RootPath, new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Itch,
            DownloadKind.Installation, "", false, false, false, DownloadState.Installing, Platform: "linux", StoreGameId: "2", Itch: installPlan));
        var installRoot = installation.Target();
        var work = await installation.OpenWorkAsync(installRoot, default);
        var opened = store.OpenSource(entry.Source, 2, 17, null, "linux", settings);
        using (var input = opened.Input)
        {
            await input.HashAsync(opened.Package, null, default);
            var candidate = installation.Extract(installRoot, work, input, default);
            var launch = Assert.Single(ItchLaunchTarget.Find(candidate.Directory, "linux"));
            installation.Publish(installRoot, candidate, opened.Package, launch);
        }
        var otherProvider = root.CreateFile("Spielearchiv/GOG/Collection/game.zip", "other provider");
        var thirdProvider = root.CreateFile("Spielearchiv/Lokal/Collection/game.zip", "third provider");
        await using var q = new RemovalQueue(root.RootPath, settings);
        var removal = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, removal.Block);
        Assert.Equal(None, (await store.RemoveAsync(settings, entry, removal, q.Manager, () => true)).Block);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(installRoot.Path, installation.FinalName, "game.sh")));
        Assert.Equal("other provider", File.ReadAllText(otherProvider));
        Assert.Equal("third provider", File.ReadAllText(thirdProvider));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_ItchKeepsUnrelatedFilesAndWorksWithoutAccount(bool inPlace)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var folder = root.CreateDirectory(inPlace ? "archive/manual" : "elsewhere");
        var path = CreateZip(folder, "one", "one.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        var entry = Assert.Single(store.List(settings));
        var selected = Path.Combine(root.GetPath("archive"), entry.Receipt.PackagePath);
        var foreign = Path.Combine(Path.GetDirectoryName(selected)!, "keep.txt");
        File.WriteAllText(foreign, "foreign");
        var other = CreateZip(folder, "two", "two.zip");
        var otherPlan = ImportPlan(root, target, other) with { UploadId = 18 };
        otherPlan = otherPlan with { Archive = otherPlan.Archive! with { Offer = otherPlan.Archive!.Offer with { Version = null } } };
        await ImportAsync(store, root, Order(otherPlan) with { Platform = "windows" }, settings);
        entry = store.List(settings).Single(row => row.Receipt.Generation == entry.Receipt.Generation);
        var installed = root.CreateFile("Library/Game/start.sh", "unchanged");
        await using var q = new RemovalQueue(root.RootPath, settings);
        using var opens = new GogArchiveManifestTests.OpenMonitor([selected]);
        var plan = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.Equal(entry.Receipt.Length, plan.ExpectedBytes);
        Assert.Equal(None, (await store.RemoveAsync(settings, entry, plan, q.Manager, () => true)).Block);
        Assert.False(File.Exists(selected));
        Assert.Equal("foreign", File.ReadAllText(foreign));
        Assert.Equal("unchanged", File.ReadAllText(installed));
        Assert.Equal(!inPlace, File.Exists(path));
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        var last = Assert.Single(store.List(settings));
        Assert.Null(last.Receipt.Evidence.Offer.Version);
        Assert.Null(last.Receipt.BuildId);
        Assert.Equal("windows", last.Receipt.Platform);
        plan = await store.PrepareRemovalAsync(settings, last, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.Equal(None, (await store.RemoveAsync(settings, last, plan, q.Manager, () => true)).Block);
        Assert.Empty(new ItchArchiveStore(root.RootPath).List(settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removal_ItchLegacyReceiptsUseCurrentSelectionWithoutReimport(bool inPlace)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory(inPlace ? "archive/manual" : "outside"), "old", "old.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        var manifest = store.Browse(settings);
        if (!inPlace)
        {
            var receipt = Assert.Single(manifest.Packages);
            var historical = receipt with { ReadablePath = false,
                PackagePath = ItchArchiveMetadata.PackagePath(receipt.Title, receipt.ProductKey, receipt.Generation, receipt.Format) };
            var oldPath = root.GetPath("archive", receipt.PackagePath);
            var historicalPath = root.GetPath("archive", historical.PackagePath);
            Directory.CreateDirectory(Path.GetDirectoryName(historicalPath)!);
            File.Move(oldPath, historicalPath);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(historicalPath)!, "receipt.json"), JsonSerializer.Serialize(historical));
            manifest = manifest with { Packages = [historical] };
        }
        File.WriteAllText(root.GetPath("archive/.retromind-itch-archive.json"), JsonSerializer.Serialize(manifest with
            { Version = inPlace ? 2 : 1, FileBindings = null }));
        var selected = Assert.Single(store.List(settings));
        await using var q = new RemovalQueue(root.RootPath, settings);
        var plan = await store.PrepareRemovalAsync(settings, selected, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.Null(selected.Receipt.Evidence.Validator);
        Assert.Equal(None, (await store.RemoveAsync(settings, selected, plan, q.Manager, () => true)).Block);
        Assert.Empty(store.List(settings));
    }

    [Fact]
    public async Task F23_ResumesV5RemovalJournalWithoutRewritingItsManifestBinding()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var source = CreateZip(root.CreateDirectory("external"), "V5 package", "legacy.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, source)), settings);
        var manifest = store.Browse(settings);
        var receipt = Assert.Single(manifest.Packages);
        var legacy = receipt with { ReadablePath = false,
            PackagePath = ItchArchiveMetadata.PackagePath(receipt.Title, receipt.ProductKey, receipt.Generation, receipt.Format) };
        var expected = root.GetPath("archive", legacy.PackagePath);
        var parent = Path.GetDirectoryName(expected)!;
        Directory.CreateDirectory(parent);
        File.Move(root.GetPath("archive", receipt.PackagePath), expected);
        File.WriteAllText(Path.Combine(parent, "receipt.json"), JsonSerializer.Serialize(legacy));
        using (var handle = new LinuxFileSystemHelper.DirectoryHandle(parent, LinuxFileSystemHelper.ReadEntryIdentity(parent)!.Value))
        {
            var bindings = new Dictionary<Guid, ItchArchiveFileBinding>
            {
                [legacy.Generation] = new(handle.ObserveFile(Path.GetFileName(expected))!.Value, handle.Identity)
            };
            File.WriteAllText(root.GetPath("archive", ItchArchiveStore.ManifestName), JsonSerializer.Serialize(manifest with
                { Version = 5, Packages = [legacy], FileBindings = bindings }));
        }
        await using var q = new RemovalQueue(root.RootPath, settings);
        var entry = Assert.Single(store.List(settings));
        var plan = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.NotEqual(None, (await store.RemoveAsync(settings, entry, plan, q.Manager, () => true,
            (step, _) => { if (step == RemovalEvent.JournalPublished) throw new IOException("interrupted"); })).Block);
        store = new ItchArchiveStore(root.RootPath);
        Assert.Equal(5, store.Browse(settings).Version);
        entry = Assert.Single(store.List(settings));
        Assert.True(entry.RemovalPending);
        var resumed = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, resumed.Block);
        Assert.Equal(None, (await store.RemoveAsync(settings, entry, resumed, q.Manager, () => true)).Block);
        Assert.Equal(ItchArchiveStore.ManifestVersion, store.Browse(settings).Version);
        Assert.Empty(store.List(settings));
        Assert.False(File.Exists(expected));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task Removal_ItchReaderLeaseAndReplacementProtectThePackage()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory("archive/manual"), "source", "old.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        var entry = Assert.Single(store.List(settings));
        await using var q = new RemovalQueue(root.RootPath, settings);
        using (var lease = store.OpenSource(entry.Source, 2, 17, null, "linux", settings).Input)
            Assert.Equal(ArchiveBusy, (await store.PrepareRemovalAsync(settings, entry, q.Manager)).Block);
        var plan = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, plan.Block);
        File.Move(path, path + ".saved");
        File.Copy(path + ".saved", path);
        Assert.NotEqual(None, (await store.RemoveAsync(settings, entry, plan, q.Manager, () => true)).Block);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(path + ".saved"));
    }

    [Theory]
    [InlineData("Moved")]
    [InlineData("Prepared")]
    [InlineData("Removed")]
    public async Task Removal_ItchResumesPersistedProgress(string boundary)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory("archive/manual"), "source", "old.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        var entry = Assert.Single(store.List(settings));
        await using var q = new RemovalQueue(root.RootPath, settings);
        var plan = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.NotEqual(None, (await store.RemoveAsync(settings, entry, plan, q.Manager, () => true, (step, _) =>
        { if (step.ToString() == boundary) throw new IOException("Interrupted"); })).Block);
        store = new ItchArchiveStore(root.RootPath);
        entry = Assert.Single(store.List(settings));
        Assert.True(entry.RemovalPending);
        var resumed = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, resumed.Block);
        Assert.Equal(None, (await store.RemoveAsync(settings, entry, resumed, q.Manager, () => true)).Block);
        Assert.Empty(store.List(settings));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("JournalPublished")]
    [InlineData("Move")]
    [InlineData("Moved")]
    [InlineData("Prepared")]
    [InlineData("Removed")]
    [InlineData("ManifestCommitted")]
    public async Task Removal_ItchManagedGenerationResumesAfterProcessExit(string boundary)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory("external"), "source", "old.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        var entry = Assert.Single(store.List(settings));
        var stored = Path.Combine(root.GetPath("archive"), entry.Receipt.PackagePath);
        root.CreateFile("removal-settings.json", JsonSerializer.Serialize(settings));
        var process = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(ItchArchiveStoreTests).Assembly.Location, "--itch-archive-removal-probe", root.RootPath, boundary })
            process.ArgumentList.Add(arg);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(process, TimeSpan.FromSeconds(30));
        Assert.True(code == 76, stdout + stderr);
        store = new ItchArchiveStore(root.RootPath);
        if (boundary == "ManifestCommitted")
        {
            var journal = root.GetPath("archive/" + ArchiveManifestJournal.Name);
            Assert.True(File.Exists(journal));
            Assert.Empty(store.List(settings));
            Assert.False(File.Exists(stored));
            Assert.True(File.Exists(path));
            var next = CreateZip(root.GetPath("external"), "next", "next.zip");
            await ImportAsync(store, root, Order(ImportPlan(root, target, next)), settings);
            Assert.False(File.Exists(journal));
            Assert.Single(store.List(settings));
            return;
        }
        entry = Assert.Single(store.List(settings));
        Assert.True(entry.RemovalPending);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var plan = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, plan.Block);
        Assert.Equal(None, (await store.RemoveAsync(settings, entry, plan, q.Manager, () => true)).Block);
        Assert.False(File.Exists(stored));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(stored)!, "receipt.json")));
        Assert.True(File.Exists(path));
        Assert.Empty(store.List(settings));
    }

    internal static async Task<int> RunArchiveRemovalProbeAsync(string profile, string boundary)
    {
        var settings = JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllText(Path.Combine(profile, "removal-settings.json")))!;
        var store = new ItchArchiveStore(profile);
        var entries = store.List(settings);
        var cleanup = store.Browse(settings).Cleanup;
        (Guid Successor, ItchPendingCleanup Pending)? automatic = cleanup == null ? null : (cleanup.Single().Key, cleanup.Single().Value);
        var entry = automatic is { } pending ? entries.Single(candidate => candidate.Receipt.Generation == pending.Pending.Previous) : Assert.Single(entries);
        await using var q = new RemovalQueue(profile, settings);
        var plan = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.Equal(None, plan.Block);
        await store.RemoveAsync(settings, entry, plan, q.Manager, () => true, (step, _) =>
        { if (step.ToString() == boundary) Environment.Exit(76); }, automatic: automatic);
        return 2;
    }

    [Fact]
    public async Task Removal_ItchPausedOfflineInstallationPinsOnlyItsGeneration()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory("archive/manual"), "source", "one.zip");
        var added = await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        var secondPath = CreateZip(root.GetPath("archive/manual"), "second", "two.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, secondPath)), settings);
        var entries = store.List(settings);
        var entry = entries.Single(row => row.Receipt.Generation == added.Receipt.Generation);
        var other = entries.Single(row => row != entry);
        var plan = ItchDownloadPlan.Create(root.RootPath, entry.Selection, null,
            Path.Combine(root.CreateDirectory("Library"), "Game")) with { ArchivedSource = entry.Source };
        var job = Order(plan) with { Id = Guid.NewGuid(), Kind = DownloadKind.Installation, State = DownloadState.Paused };
        Assert.True(DownloadQueueStore.IsValid(job));
        using (var queue = new DownloadQueueStore(root.GetPath("queue", "queue.json")))
        {
            queue.Load(); queue.Save([job], isPaused: true);
        }
        await using (var q = new RemovalQueue(root.RootPath, settings))
        {
            var blocked = await store.PrepareRemovalAsync(settings, entry, q.Manager);
            Assert.Equal(InUse, blocked.Block);
            Assert.Equal(ArchiveUse.Paused, blocked.Use);
            Assert.Equal(None, (await store.PrepareRemovalAsync(settings, other, q.Manager)).Block);
        }
        using (var queue = new DownloadQueueStore(root.GetPath("queue", "queue.json")))
        {
            queue.Load(); queue.Save([job with { State = DownloadState.Completed }]);
        }
        await using var completed = new RemovalQueue(root.RootPath, settings);
        var removal = await store.PrepareRemovalAsync(settings, entry, completed.Manager);
        Assert.Equal(None, removal.Block);
        Assert.Equal(None, (await store.RemoveAsync(settings, entry, removal, completed.Manager, () => true)).Block);
        Assert.True(File.Exists(secondPath));
    }

    [Fact]
    public async Task PrivateMount_RemovalItchResumesOnConfirmedMedium()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var original = root.CreateDirectory("Original");
        var mount = root.CreateDirectory("archive");
        var spare = root.CreateDirectory("Spare");
        var attached = false;
        var spareAttached = false;
        try
        {
            Bind();
            var (store, settings, target) = Configure(root, mount);
            var path = CreateZip(root.CreateDirectory("archive/manual"), "source", "old.zip");
            await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
            var selected = Assert.Single(store.List(settings));
            var oldMount = LinuxFileSystemHelper.ReadEntryIdentity(mount)!.Value.MountId;
            await using var q = new RemovalQueue(root.RootPath, settings);
            var plan = await store.PrepareRemovalAsync(settings, selected, q.Manager);
            await store.RemoveAsync(settings, selected, plan, q.Manager, () => true, (step, _) =>
            { if (step == RemovalEvent.Prepared) throw new IOException("Interrupted"); });
            Assert.True(Assert.Single(store.List(settings)).RemovalPending);
            Unbind();
            GogArchiveManifestTests.MountCommand("mount", "--bind", spare, spare);
            spareAttached = true;
            Bind();
            Assert.NotEqual(oldMount, LinuxFileSystemHelper.ReadEntryIdentity(mount)!.Value.MountId);
            selected = Assert.Single(store.List(settings));
            plan = await store.PrepareRemovalAsync(settings, selected, q.Manager);
            Assert.Equal(None, plan.Block);
            Assert.Equal(None, (await store.RemoveAsync(settings, selected, plan, q.Manager, () => true)).Block);
            Assert.Empty(store.List(settings));
        }
        finally
        {
            if (attached) Unbind();
            if (spareAttached) GogArchiveManifestTests.MountCommand("umount", spare);
        }
        void Bind() { GogArchiveManifestTests.MountCommand("mount", "--bind", original, mount); attached = true; }
        void Unbind() { GogArchiveManifestTests.MountCommand("umount", mount); attached = false; }
    }
}
