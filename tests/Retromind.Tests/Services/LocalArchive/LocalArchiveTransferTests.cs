using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Services.Stores;
using Retromind.Services.Downloads;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Services.LocalArchive.LocalArchiveFailure;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Fact]
    public async Task TransferExternalMultipartPreservesOriginalsAndRelativeLayout()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var exe = LocalGameInstallerTests.MakePe(root, "Downloads/setup.exe");
        var bin = root.CreateFile("Downloads/setup-1.bin", "data");
        var nested = root.CreateFile("Downloads/data/extra.dat", "extra");
        var source = new[] { exe, bin, nested }.ToDictionary(path => path, File.ReadAllBytes);
        var selection = await store.InspectImportAsync(exe);
        Assert.Equal(LocalTransferKind.External, selection.Transfer!.Kind);
        Assert.Equal(bin, Assert.Single(selection.Candidates).File.Path);
        var extra = Assert.Single(await store.InspectImportCompanionsAsync(selection, [nested]));
        var result = await store.ImportAsync(Request(selection) with
        {
            Companions = [Assert.Single(selection.Candidates).File, extra], TargetFolder = "SpellForce/Community Patch"
        });
        Assert.Equal(3, result.FilesHashed);
        Assert.Equal(source.Values.Sum(bytes => bytes.LongLength), result.BytesHashed);
        var manifest = (await store.BrowseAsync())!;
        Assert.Equal(3, manifest.Files.Length);
        Assert.Equal("SpellForce/Community Patch/setup.exe", Assert.Single(Assert.Single(manifest.Products).Packages).Entry);
        foreach (var (path, bytes) in source)
        {
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(store.ArchiveFolder, "SpellForce/Community Patch",
                Path.GetRelativePath(root.GetPath("Downloads"), path))));
        }
        Assert.Null(await store.PendingTransferAsync());
        Assert.Empty(Directory.GetDirectories(store.ArchiveFolder, ".retromind-local-transfer-*"));
    }

    [Fact]
    public async Task TransferRejectsIndependentInstallerAndDestinationCollisionWithoutChangingFiles()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var main = Native(root, "Downloads/install.sh");
        var other = Native(root, "Downloads/another.sh");
        var collision = root.CreateFile("Archive/Fixture/install.sh", "keep");
        var selection = await store.InspectImportAsync(main);
        var companions = await store.InspectImportCompanionsAsync(selection, [other]);
        await Fails(DifferentPackage, () => store.ImportAsync(Request(selection) with { TargetFolder = "New", Companions = companions }));
        await Fails(TargetExists, () => store.ImportAsync(Request(selection) with { TargetFolder = "Fixture" }));
        Assert.Equal("Fixture (2)", await store.SuggestTargetAsync("Fixture"));
        Assert.Equal("keep", File.ReadAllText(collision));
        Assert.True(File.Exists(main));
        Assert.True(File.Exists(other));
        Assert.Null(await store.PendingTransferAsync());
    }

    [Theory]
    [InlineData(nameof(LocalTransferCheckpoint.Intent))]
    [InlineData(nameof(LocalTransferCheckpoint.Stage))]
    [InlineData(nameof(LocalTransferCheckpoint.CopyCreated))]
    [InlineData(nameof(LocalTransferCheckpoint.CopyWritten))]
    [InlineData(nameof(LocalTransferCheckpoint.CopiedBeforeSave))]
    [InlineData(nameof(LocalTransferCheckpoint.PartSaved))]
    [InlineData(nameof(LocalTransferCheckpoint.Published))]
    [InlineData(nameof(LocalTransferCheckpoint.Registered))]
    [InlineData(nameof(LocalTransferCheckpoint.ProviderCompleted))]
    [InlineData(nameof(LocalTransferCheckpoint.GuardCleared))]
    public async Task TransferCopyResumesAfterEveryDurableBoundary(string boundary)
    {
        var checkpoint = Enum.Parse<LocalTransferCheckpoint>(boundary);
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var main = LocalGameInstallerTests.MakePe(root, "Downloads/setup.exe");
        var bin = root.CreateFile("Downloads/setup-1.bin", "original data");
        await TerminateTransferProcess(root, store, checkpoint, main, null);
        Assert.NotNull(await store.PendingTransferAsync());
        var result = await store.ResumeTransferAsync(null);
        Assert.Null(await store.PendingTransferAsync());
        var manifest = (await store.BrowseAsync())!;
        Assert.Equal(result.Package, Assert.Single(Assert.Single(manifest.Products).Packages).Id);
        Assert.Equal(2, manifest.Files.Length);
        foreach (var path in new[] { main, bin })
            Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(store.ArchiveFolder, "Fixture", Path.GetFileName(path))));
    }

    [Theory]
    [InlineData(nameof(LocalTransferCheckpoint.Intent))]
    [InlineData(nameof(LocalTransferCheckpoint.Stage))]
    [InlineData(nameof(LocalTransferCheckpoint.MovedBeforeSave))]
    [InlineData(nameof(LocalTransferCheckpoint.PartSaved))]
    [InlineData(nameof(LocalTransferCheckpoint.Published))]
    [InlineData(nameof(LocalTransferCheckpoint.Registered))]
    [InlineData(nameof(LocalTransferCheckpoint.ProviderCompleted))]
    [InlineData(nameof(LocalTransferCheckpoint.GuardCleared))]
    public async Task TransferGogMultipartResumesAfterProcessExit(string boundary)
    {
        var checkpoint = Enum.Parse<LocalTransferCheckpoint>(boundary);
        using var root = new TemporaryDirectory();
        var main = LocalGameInstallerTests.MakePe(root, "archive/SpellForce/setup_patch.exe");
        var bin = root.CreateFile("archive/SpellForce/setup_patch-1.bin", "original data");
        var other = root.CreateFile("archive/SpellForce/keep.txt", "keep");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog,
            [new("SpellForce", ["setup_patch.exe"]), new("SpellForce", ["setup_patch-1.bin", "keep.txt"])], []);
        var identities = new[] { main, bin }.Select(LinuxFileSystemHelper.ReadEntryIdentity).ToArray();
        var local = Existing(root);
        await TerminateTransferProcess(root, local, checkpoint, main, settings);
        var afterExit = await gog.LoadAsync(settings);
        if ((int)checkpoint < (int)LocalTransferCheckpoint.ProviderCompleted)
            Assert.Equal(2, afterExit.IgnoredImports.Length);
        await using var q = new RemovalQueue(root.RootPath, settings);
        local = TransferStore(root, settings, q, gog);
        var result = await local.ResumeTransferAsync(null);
        Assert.Null(await local.PendingTransferAsync());
        Assert.Equal(new[] { "SpellForce/setup_patch.exe", "SpellForce/setup_patch-1.bin" }, result.MovedGogPaths);
        Assert.Equal(new[] { "keep.txt" }, Assert.Single((await gog.LoadAsync(settings)).IgnoredImports).Files);
        Assert.Equal("keep", File.ReadAllText(other));
        Assert.False(File.Exists(main));
        Assert.False(File.Exists(bin));
        Assert.Equal(identities, new[] { main, bin }.Select(path =>
            LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(local.ArchiveFolder, "Fixture", Path.GetFileName(path)))).ToArray());
        var manifest = (await local.BrowseAsync())!;
        Assert.Equal(result.Package, Assert.Single(Assert.Single(manifest.Products).Packages).Id);
        Assert.Equal(2, manifest.Files.Length);
        Assert.False(File.Exists(root.GetPath("archive", Retromind.Services.ArchiveRemoval.ArchiveTransferGuard.Name)));
    }

    [Theory]
    [InlineData("Close Combat II", "Close Combat I", LocalArchivePackageType.MainGame, true)]
    [InlineData("Arcanum", "Arcanum Community Patch", LocalArchivePackageType.Patch, true)]
    [InlineData("Unassigned", "Unknown Installer", LocalArchivePackageType.MainGame, false)]
    public async Task TransferGogInstallerUsesSameRegistrationForIgnoredAndUnknown(string folder, string title,
        LocalArchivePackageType type, bool ignore)
    {
        using var root = new TemporaryDirectory();
        var main = Native(root, $"archive/{folder}/install.sh");
        var keep = root.CreateFile($"archive/{folder}/keep.txt", "keep");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        GogArchiveAssignment[] assignments = ignore ? [new("11", folder, folder)] : [];
        await SeedTransferIgnores(root, settings, gog, ignore ? [new(folder, ["install.sh"])] : [], assignments);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var store = TransferStore(root, settings, q, gog);
        var selected = await store.InspectImportAsync(main);
        Assert.Equal(LocalTransferKind.Gog, selected.Transfer!.Kind);
        var result = await store.ImportAsync(Request(selected) with { Title = title, Name = title, Type = type,
            OriginHint = "Bonus", TargetFolder = title });
        Assert.Equal(1, result.FilesHashed);
        Assert.False(File.Exists(main));
        Assert.Equal("keep", File.ReadAllText(keep));
        Assert.Empty((await gog.LoadAsync(settings)).IgnoredImports);
        Assert.Equal(assignments, (await gog.LoadAsync(settings)).Assignments);
        var product = Assert.Single((await store.BrowseAsync())!.Products);
        Assert.Equal(title, product.Title);
        Assert.Equal("Bonus", Assert.Single(product.Packages).OriginHint);
    }

    [Fact]
    public async Task TransferProtectsExplicitGogBindingAndCompanionsEvenWithIgnore()
    {
        using var root = new TemporaryDirectory();
        var file = LocalGameInstallerTests.MakePe(root, "archive/Game/setup.exe");
        var bin = root.CreateFile("archive/Game/setup-1.bin", "data");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [new("Game", ["setup.exe", "setup-1.bin"])],
            [new("11", "Game", "Game", InstallerSets: [new("Game", "setup.exe")])]);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var local = TransferStore(root, settings, q, gog);
        var selection = await local.InspectImportAsync(file);
        await Fails(AlreadyRegistered, () => local.ImportAsync(Request(selection) with { TargetFolder = "Game" }));
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(bin));
        Assert.Single((await gog.LoadAsync(settings)).IgnoredImports);
        Assert.Null(await local.PendingTransferAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferReturnPreservesOriginalFilesAndIgnores(bool published)
    {
        using var root = new TemporaryDirectory();
        var file = LocalGameInstallerTests.MakePe(root, "archive/Game/setup.exe");
        var bin = root.CreateFile("archive/Game/setup-1.bin", "data");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [new("Game", ["setup.exe", "setup-1.bin"])], []);
        await TerminateTransferProcess(root, Existing(root),
            published ? LocalTransferCheckpoint.Published : LocalTransferCheckpoint.MovedBeforeSave, file, settings);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var local = TransferStore(root, settings, q, gog);
        Assert.True(await local.PendingTransferAsync() is { Registered: false });
        await local.ReturnTransferAsync();
        Assert.Null(await local.PendingTransferAsync());
        Assert.True(File.Exists(file));
        Assert.Equal("data", File.ReadAllText(bin));
        Assert.Single((await gog.LoadAsync(settings)).IgnoredImports);
        Assert.Empty((await local.BrowseAsync())!.Products);
        Assert.False(Directory.Exists(Path.Combine(local.ArchiveFolder, "Fixture")));
    }

    [Fact]
    public async Task TransferChangedSourceAndLateCollisionRemainRecoverableWithoutOverwrite()
    {
        using var root = new TemporaryDirectory();
        var file = LocalGameInstallerTests.MakePe(root, "Downloads/setup.exe");
        var bin = root.CreateFile("Downloads/setup-1.bin", "data");
        var local = Existing(root);
        await TerminateTransferProcess(root, local, LocalTransferCheckpoint.PartSaved, file, null);
        var foreign = root.CreateFile("Archive/Fixture/setup.exe", "foreign");
        await Fails(TargetExists, () => local.ResumeTransferAsync(null));
        Assert.Equal("foreign", File.ReadAllText(foreign));
        File.Delete(foreign);
        Directory.Delete(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(bin, "changed");
        await Fails(ChangedFile, () => local.ResumeTransferAsync(null));
        await local.ReturnTransferAsync();
        Assert.Null(await local.PendingTransferAsync());
        Assert.Equal("changed", File.ReadAllText(bin));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(nameof(LocalTransferCheckpoint.PartSaved), false)]
    [InlineData(nameof(LocalTransferCheckpoint.PartSaved), true)]
    [InlineData(nameof(LocalTransferCheckpoint.Published), false)]
    [InlineData(nameof(LocalTransferCheckpoint.Published), true)]
    public async Task F28F_ConfirmedExternalCopyCanResumeAfterOriginalChanges(string phase, bool remove)
    {
        using var root = new TemporaryDirectory();
        var main = LocalGameInstallerTests.MakePe(root, "Downloads/setup.exe");
        var original = File.ReadAllBytes(main);
        var bin = root.CreateFile("Downloads/setup-1.bin", "data");
        var local = Existing(root);
        await TerminateTransferProcess(root, local, Enum.Parse<LocalTransferCheckpoint>(phase), main, null);
        if (remove) File.Delete(main);
        else File.AppendAllText(main, "changed source");
        var result = await local.ResumeTransferAsync(null);
        Assert.Null(await local.PendingTransferAsync());
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(local.ArchiveFolder, "Fixture/setup.exe")));
        Assert.Equal("data", File.ReadAllText(bin));
        Assert.Equal(result.Package, Assert.Single(Assert.Single((await local.BrowseAsync())!.Products).Packages).Id);
        Assert.Equal(!remove, File.Exists(main));
    }

    [Fact]
    public async Task F28F_ReturnOfIncompleteExternalCopyRetainsLastCopiedPartAndReleasesJournal()
    {
        using var root = new TemporaryDirectory();
        var main = LocalGameInstallerTests.MakePe(root, "Downloads/setup.exe");
        var original = File.ReadAllBytes(main);
        var bin = root.CreateFile("Downloads/setup-1.bin", "data");
        var local = Existing(root);
        await TerminateTransferProcess(root, local, LocalTransferCheckpoint.PartSaved, main, null);
        File.Delete(main);
        File.WriteAllText(bin, "changed");
        await Fails(ChangedFile, () => local.ResumeTransferAsync(null));
        await local.ReturnTransferAsync();
        Assert.Null(await local.PendingTransferAsync());
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(local.ArchiveFolder, "Fixture/setup.exe")));
        Assert.Equal("changed", File.ReadAllText(bin));
        Assert.Empty((await local.BrowseAsync())!.Products);
        await AddAsync(local, Native(root, "Archive/independent.sh"));
    }

    [Fact]
    public async Task F28F_RegisteredGogTransferDoesNotReclaimReoccupiedSourceAfterGuardCleared()
    {
        using var root = new TemporaryDirectory();
        var main = LocalGameInstallerTests.MakePe(root, "archive/Game/setup.exe");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [new("Game", ["setup.exe"])], []);
        await TerminateTransferProcess(root, Existing(root), LocalTransferCheckpoint.GuardCleared, main, settings);
        File.WriteAllText(main, "new independent file");
        await SeedTransferIgnores(root, settings, gog, [new("Game", ["setup.exe"])], []);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var local = TransferStore(root, settings, q, gog);
        var result = await local.ResumeTransferAsync(null);
        Assert.Null(await local.PendingTransferAsync());
        Assert.Equal("new independent file", File.ReadAllText(main));
        Assert.Equal(new[] { "setup.exe" }, Assert.Single((await gog.LoadAsync(settings)).IgnoredImports).Files);
        Assert.Equal(result.Package, Assert.Single(Assert.Single((await local.BrowseAsync())!.Products).Packages).Id);
        Assert.False(File.Exists(root.GetPath("archive", Retromind.Services.ArchiveRemoval.ArchiveTransferGuard.Name)));
    }

    [Fact]
    public async Task F28F_TransferCapacityRejectedBeforeProviderGuardOrMove()
    {
        using var root = new TemporaryDirectory();
        var main = Native(root, "archive/Game/setup.sh");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [new("Game", ["setup.sh"])], []);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var local = TransferStore(root, settings, q, gog);
        await AddAsync(local, Native(root, "Archive/baseline.sh"));
        var initial = (await local.BrowseAsync())!;
        var files = Enumerable.Range(0, LocalArchiveManifest.MaxProducts).Select(i =>
            new LocalArchiveFile($"fixture/{i}.sh", 1, new string('A', 64))).ToArray();
        var products = files.Select((file, i) => new LocalArchiveProduct(Guid.NewGuid(), $"Product {i}",
            [new(Guid.NewGuid(), LocalArchivePackageType.MainGame, $"Package {i}", LocalInstallPlatform.Linux,
                file.Path, [], DateTimeOffset.UtcNow)])).ToArray();
        File.WriteAllText(ManifestPath(local), JsonSerializer.Serialize(initial with { Products = products, Files = files }, LocalArchiveManifest.Json));
        var selection = await local.InspectImportAsync(main);
        await Fails(ArchiveTooLarge, () => local.ImportAsync(Request(selection) with { TargetFolder = "Fixture" }));
        Assert.True(File.Exists(main));
        Assert.Null(await local.PendingTransferAsync());
        Assert.False(File.Exists(root.GetPath("archive", Retromind.Services.ArchiveRemoval.ArchiveTransferGuard.Name)));
        Assert.Equal(new[] { "setup.sh" }, Assert.Single((await gog.LoadAsync(settings)).IgnoredImports).Files);
    }

    [Fact]
    public async Task TransferProtectsGogV6ReceiptAndLeavesItUnchangedWhenMovingBonus()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        var staged = LocalGameInstallerTests.MakePe(root, "staging/setup.exe");
        var bytes = File.ReadAllBytes(staged);
        var target = await gog.ResolveDestinationAsync(settings, GogArchiveVolume.Validate(settings), new("11", "Game", null), null, default);
        var file = new GogInstallerDownloadFile("", "setup.exe", bytes.Length)
        {
            Checksum = new(bytes.Length, Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes)))
        };
        var package = new GogInstallerPackage("11", GogInstallPlatform.Windows, "Game", "1.0", [file])
            { GroupId = "fixture", Language = "en" };
        await gog.PublishDownloadAsync(target, package, new(Path.GetDirectoryName(staged)!, staged, [staged]), null, null, default);
        var receipt = Assert.Single((await gog.LoadOverviewAsync(settings)).Receipts);
        var directory = Path.Combine(root.GetPath("archive"), receipt.SourceDirectory);
        var entry = Path.Combine(directory, "setup.exe");
        var receiptPath = Directory.EnumerateFiles(directory, GogArchivePackageReceipt.Prefix + "*.json").Single();
        var evidence = File.ReadAllBytes(receiptPath);
        var bonus = Path.Combine(directory, "community.sh");
        File.WriteAllText(bonus, "#!/bin/sh\nexit 0\n");
        await using var q = new RemovalQueue(root.RootPath, settings);
        var local = TransferStore(root, settings, q, gog);
        await Fails(AlreadyRegistered, async () => await local.ImportAsync(Request(await local.InspectImportAsync(entry)) with { TargetFolder = "Main" }));
        var result = await local.ImportAsync(Request(await local.InspectImportAsync(bonus)) with { TargetFolder = "Community" });
        Assert.Equal(1, result.FilesHashed);
        Assert.Equal(evidence, File.ReadAllBytes(receiptPath));
        Assert.Equal(bytes, File.ReadAllBytes(entry));
        Assert.False(File.Exists(bonus));
    }

    [Fact]
    public async Task TransferItchUnknownInstallerFromConfirmedArchive()
    {
        using var root = new TemporaryDirectory();
        var itch = new ItchArchiveStore(root.RootPath);
        var directory = root.CreateDirectory("itch.io");
        var target = itch.Configure(directory, portable: false, new DownloadSettings(), importExisting: true);
        var settings = new DownloadSettings { ItchArchiveDirectory = target.Path, ItchArchiveIdentity = target.Id,
            ItchArchiveInode = target.Inode, ItchArchiveFileSystem = target.FileSystem };
        var file = Native(root, "itch.io/Unassigned/setup.sh");
        await using var q = new RemovalQueue(root.RootPath, settings);
        var local = TransferStore(root, settings, q, new());
        var selection = await local.InspectImportAsync(file);
        Assert.Equal(LocalTransferKind.Itch, selection.Transfer!.Kind);
        await local.ImportAsync(Request(selection) with { TargetFolder = "Unknown" });
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(Path.Combine(local.ArchiveFolder, "Unknown/setup.sh")));
        Assert.Empty(itch.Browse(settings).Packages);
    }

    [Fact]
    public async Task TransferLocalRegistrationUsesExistingFiles()
    {
        using var root = new TemporaryDirectory();
        var local = Existing(root);
        var file = Native(root, "Archive/Existing/setup.sh");
        var stamp = LinuxFileSystemHelper.ReadEntryIdentity(file);
        var selection = await local.InspectImportAsync(file);
        Assert.Null(selection.Transfer);
        await local.ImportAsync(Request(selection));
        Assert.Equal(stamp, LinuxFileSystemHelper.ReadEntryIdentity(file));
        Assert.Null(await local.PendingTransferAsync());
    }

    [Fact]
    public async Task TransferPrivateMount_RejectsProviderAliasAndCrossMountMoveButCopiesExternal()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var file = Native(root, "archive/Game/setup.sh");
        var settings = GogArchiveManifestTests.Confirm(root);
        var alias = root.CreateDirectory("Alias");
        var external = root.CreateDirectory("External");
        var localRoot = root.CreateDirectory("Archive");
        await using var q = new RemovalQueue(root.RootPath, settings);
        GogArchiveManifestTests.MountCommand("mount", "--bind", root.GetPath("archive"), alias);
        try
        {
            var local = TransferStore(root, settings, q, new());
            await Fails(UnsafeFile, () => local.InspectImportAsync(Path.Combine(alias, "Game/setup.sh")));
            GogArchiveManifestTests.MountCommand("mount", "-t", "tmpfs", "-o", "size=16m", "none", localRoot);
            try
            {
                await Fails(UnsupportedFileSystem, () => local.InspectImportAsync(file));
                var copy = Native(root, "External/other.sh");
                var choice = await local.InspectImportAsync(copy);
                Assert.Equal(LocalTransferKind.External, choice.Transfer!.Kind);
                await local.ImportAsync(Request(choice) with { TargetFolder = "External" });
                Assert.True(File.Exists(copy));
                Assert.True(File.Exists(Path.Combine(localRoot, "External/other.sh")));
                var large = Native(root, "External/large.sh");
                using (var stream = File.OpenWrite(large)) stream.SetLength(32L * 1024 * 1024);
                await Fails(InsufficientSpace, async () => await local.ImportAsync(
                    Request(await local.InspectImportAsync(large)) with { TargetFolder = "Too large" }));
                Assert.Null(await local.PendingTransferAsync());
                Assert.Equal(32L * 1024 * 1024, new FileInfo(large).Length);
            }
            finally { GogArchiveManifestTests.MountCommand("umount", localRoot); }
        }
        finally { GogArchiveManifestTests.MountCommand("umount", alias); }
    }

    [Fact]
    public async Task TransferUiRefreshesIgnoredRowsAndLinksWithoutProviderRequests()
    {
        using var root = new TemporaryDirectory();
        var main = Native(root, "archive/Arcanum/community.sh");
        var keep = Native(root, "archive/Arcanum/extra.sh");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        var previous = await gog.LoadAsync(settings);
        await SeedTransferIgnores(root, settings, gog, [new("Arcanum", ["community.sh"]), new("Arcanum", ["extra.sh"])],
            [new("11", "Arcanum", "Arcanum")]);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var local = TransferStore(root, settings, q, gog);
        using var api = new Api([], [], signedIn: false);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), gog, removalQueue: q.Manager);
        vm.ConfigureLocalArchive(() => local, (_, _) => Task.FromResult<LocalArchiveEditResult?>(null), null, _ => Task.CompletedTask);
        vm.ConfigureLocalTransfer(async paths =>
        {
            Assert.Equal(main, Assert.Single(paths));
            var selection = await local.InspectImportAsync(main);
            var result = await local.ImportAsync(Request(selection) with { TargetFolder = "Arcanum Patch",
                Type = LocalArchivePackageType.Patch, GameLink = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Gog,
                    Guid.ParseExact(previous.ArchiveId!, "N"), "11", "Arcanum") });
            await vm.RefreshImportedLocalPackagesAsync([result]);
            await vm.RefreshTransferredGogPathsAsync(result.MovedGogPaths!.ToHashSet(StringComparer.Ordinal));
        });
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.LoadLocalArchiveAsync();
        await vm.OpenIgnoredInventory.ExecuteAsync(null);
        vm.IgnoredSearch = "community";
        vm.SetIgnoredSelection(vm.VisibleIgnoredRows);
        Assert.True(vm.TransferIgnoredSelection.CanExecute(null));
        await vm.TransferIgnoredSelection.ExecuteAsync(null);
        Assert.Equal("community", vm.IgnoredSearch);
        Assert.Empty(vm.VisibleIgnoredRows);
        vm.IgnoredSearch = "";
        Assert.Contains("extra.sh", Assert.Single(vm.VisibleIgnoredRows).Name);
        Assert.True(File.Exists(keep));
        Assert.False(File.Exists(main));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task TransferRegisteredExternalCopyDoesNotDependOnOriginalAnymore()
    {
        using var root = new TemporaryDirectory();
        var main = Native(root, "Downloads/setup.sh");
        var local = Existing(root);
        await TerminateTransferProcess(root, local, LocalTransferCheckpoint.Registered, main, null);
        Directory.Delete(Path.GetDirectoryName(main)!, recursive: true);
        var result = await local.ResumeTransferAsync(null);
        Assert.Equal(0, result.FilesHashed);
        Assert.Null(await local.PendingTransferAsync());
        Assert.True(File.Exists(Path.Combine(local.ArchiveFolder, "Fixture/setup.sh")));
    }

    [Fact]
    public async Task TransferPrivateMount_ResumesOnConfirmedRemountWithoutReusingForeignMedium()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var disk = root.CreateDirectory("Disk");
        var mount = root.CreateDirectory("Mounted");
        var spare = root.CreateDirectory("Spare");
        var profile = root.CreateDirectory("Profile");
        var foreign = root.CreateDirectory("Foreign");
        GogArchiveManifestTests.MountCommand("mount", "--bind", disk, mount);
        var attached = true;
        var spareAttached = false;
        try
        {
            var localRoot = root.CreateDirectory("Mounted", "Local");
            var external = Native(root, "Downloads/setup.sh");
            var store = new LocalArchiveStore(profile, localRoot, transferCheckpoint: checkpoint =>
            {
                if (checkpoint == LocalTransferCheckpoint.Published) throw new IOException("interrupted");
            });
            var selection = await store.InspectImportAsync(external);
            await Assert.ThrowsAsync<IOException>(() => store.ImportAsync(Request(selection) with { TargetFolder = "Fixture" }));
            var identity = StoreDirectoryDeletionHelper.CaptureDirectory(localRoot);
            string? binding;
            using (var handle = new LinuxFileSystemHelper.DirectoryHandle(identity.Path, identity.Entry))
                binding = handle.ReadExtFileSystemBinding();
            GogArchiveManifestTests.MountCommand("umount", mount);
            attached = false;
            GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, mount);
            attached = true;
            await Assert.ThrowsAnyAsync<IOException>(() => store.ResumeTransferAsync(null));
            Assert.Empty(Directory.GetFileSystemEntries(foreign));
            GogArchiveManifestTests.MountCommand("umount", mount);
            attached = false;
            GogArchiveManifestTests.MountCommand("mount", "--bind", spare, spare);
            spareAttached = true;
            GogArchiveManifestTests.MountCommand("mount", "--bind", disk, mount);
            attached = true;
            var reopened = new LocalArchiveStore(profile, localRoot);
            if (binding != null)
            {
                await reopened.ResumeTransferAsync(null);
                Assert.Null(await reopened.PendingTransferAsync());
            }
            else await Fails(DifferentArchive, () => reopened.ResumeTransferAsync(null));
            Assert.True(File.Exists(external));
        }
        finally
        {
            if (attached) GogArchiveManifestTests.MountCommand("umount", mount);
            if (spareAttached) GogArchiveManifestTests.MountCommand("umount", spare);
        }
    }

    [Fact]
    public async Task TransferSuggestedIgnoredGroupWithNonstandardCompanion()
    {
        using var root = new TemporaryDirectory();
        var installer = Native(root, "archive/Game/setup.sh");
        var member = root.CreateFile("archive/Game/extra.dat", "needed");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [new("Game", ["setup.sh", "extra.dat"])], []);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var store = TransferStore(root, settings, q, gog);
        var selection = await store.InspectImportAsync(installer);
        Assert.Equal(member, Assert.Single(selection.Candidates).File.Path);
        await store.ImportAsync(Request(selection) with { TargetFolder = "Game" });
        Assert.False(File.Exists(installer));
        Assert.False(File.Exists(member));
        Assert.Empty((await gog.LoadAsync(settings)).IgnoredImports);
    }

    [Fact]
    public async Task TransferFailedManifestSaveKeepsGogIgnoresUntilRetry()
    {
        using var root = new TemporaryDirectory();
        var installer = Native(root, "archive/Game/setup.sh");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [new("Game", ["setup.sh"])], []);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var failing = new LocalArchiveStore(root.RootPath, root.CreateDirectory("Archive"),
            () => throw new IOException("synthetic manifest save failure"), sharedSettings: settings,
            transferQueue: q.Manager, transferGog: gog);
        var selection = await failing.InspectImportAsync(installer);
        await Fails(CannotSave, () => failing.ImportAsync(Request(selection) with { TargetFolder = "Game" }));
        Assert.Single((await gog.LoadAsync(settings)).IgnoredImports);
        Assert.NotNull(await failing.PendingTransferAsync());
        Assert.False(File.Exists(installer));
        Assert.True(File.Exists(Path.Combine(failing.ArchiveFolder, "Game/setup.sh")));
        var local = TransferStore(root, settings, q, gog);
        await local.ResumeTransferAsync(null);
        Assert.Null(await local.PendingTransferAsync());
        Assert.Empty((await gog.LoadAsync(settings)).IgnoredImports);
        Assert.Single((await local.BrowseAsync())!.Products);
    }

    private static LocalArchiveStore TransferStore(TemporaryDirectory root, DownloadSettings settings, RemovalQueue q,
        GogArchiveManifestStore gog) => new(root.RootPath, root.CreateDirectory("Archive"), sharedSettings: settings,
            transferQueue: q.Manager, transferGog: gog);

    private static async Task SeedTransferIgnores(TemporaryDirectory root, DownloadSettings settings, GogArchiveManifestStore gog,
        GogArchiveIgnoredImport[] ignores, GogArchiveAssignment[] assignments)
    {
        var current = await gog.LoadAsync(settings);
        File.WriteAllText(GogArchiveManifestTests.Primary(root), JsonSerializer.Serialize(
            new GogArchiveManifest(GogArchiveManifest.CurrentSchema, current.ArchiveId!, [.. assignments], [.. ignores]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(GogArchiveManifestStatus.Ready, (await gog.LoadAsync(settings)).Status);
    }

    private static async Task TerminateTransferProcess(TemporaryDirectory root, LocalArchiveStore store,
        LocalTransferCheckpoint checkpoint, string main, DownloadSettings? settings)
    {
        root.CreateFile("transfer-probe.json", JsonSerializer.Serialize(new TransferProbe(main, checkpoint, settings)));
        var process = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(LocalArchiveStoreTests).Assembly.Location, "--local-archive-probe",
                     root.RootPath, store.ArchiveFolder, "transfer" })
            process.ArgumentList.Add(arg);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(process, TimeSpan.FromSeconds(25));
        Assert.True(code == 75, $"exit={code}: {stdout} {stderr}");
    }

    private sealed record TransferProbe(string Main, LocalTransferCheckpoint Finish, DownloadSettings? Settings);

    private static async Task<int> RunTransferProbe(string profile, string archive)
    {
        var probe = JsonSerializer.Deserialize<TransferProbe>(File.ReadAllText(Path.Combine(profile, "transfer-probe.json")))!;
        await using var q = probe.Settings == null ? null : new RemovalQueue(profile, probe.Settings);
        var store = new LocalArchiveStore(profile, archive, sharedSettings: probe.Settings, transferQueue: q?.Manager,
            transferCheckpoint: checkpoint => { if (checkpoint == probe.Finish) Environment.Exit(75); });
        var selection = await store.InspectImportAsync(probe.Main);
        await store.ImportAsync(Request(selection) with { TargetFolder = "Fixture" });
        return 2;
    }
}
