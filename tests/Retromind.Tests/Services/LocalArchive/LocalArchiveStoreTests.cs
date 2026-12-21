using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Services.LocalArchive.LocalArchiveFailure;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Fact]
    public async Task NativeInstallerRemainsAtItsPathAndSurvivesProcessRestartAndRelocation()
    {
        using var root = new TemporaryDirectory();
        var store = new LocalArchiveStore(root.RootPath);
        Assert.Null(await store.BrowseAsync());
        Assert.False(Directory.Exists(store.ArchiveFolder));
        Assert.Equal(store.ArchiveFolder, await store.PrepareFolderAsync());
        var path = Native(root, "Spielearchiv/Lokal/Strategie/Äther/世界/setup.run");
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        var before = File.GetLastWriteTimeUtc(path);
        var beforeInode = LinuxFileSystemHelper.ReadEntryIdentity(path);
        var added = await AddAsync(store, path, title: "Äther");
        Assert.Equal(1, added.FilesHashed);
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
        Assert.Equal(beforeInode, LinuxFileSystemHelper.ReadEntryIdentity(path));
        Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(path));
        var original = Assert.IsType<LocalArchiveManifest>(await store.BrowseAsync());
        var manifest = Assert.Single(await Probe(root, store.ArchiveFolder, "read"));
        Assert.Equal($"{original.Archive:N} {added.Product:N} {added.Package:N}", manifest);
        var moved = root.GetPath("Backup der Installer");
        Directory.Move(store.ArchiveFolder, moved);
        var reopened = new LocalArchiveStore(root.RootPath, moved);
        var restored = Assert.IsType<LocalArchiveManifest>(await reopened.BrowseAsync());
        Assert.Equal(original.Archive, restored.Archive);
        var package = Assert.Single(Assert.Single(restored.Products).Packages);
        Assert.Equal(added.Package, package.Id);
        Assert.Equal(LocalInstallPlatform.Linux, package.Platform);
        Assert.True(File.Exists(Path.Combine(reopened.ArchiveFolder, package.Entry)));
        await Fails(Unavailable, () => store.BrowseAsync());
        var identity = StoreDirectoryDeletionHelper.CaptureDirectory(moved);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(identity.Path, identity.Entry);
        if (directory.ReadExtFileSystemBinding() != null)
        {
            var clone = root.CreateDirectory("Clone", LocalArchiveManifest.MetadataDirectory);
            foreach (var name in new[] { LocalArchiveStore.ManifestName, LocalArchiveStore.MarkerName })
                File.Copy(Path.Combine(moved, LocalArchiveManifest.MetadataDirectory, name), Path.Combine(clone, name));
            await Fails(DifferentArchive, () => new LocalArchiveStore(root.RootPath, root.GetPath("Clone")).BrowseAsync());
        }
    }

    [Fact]
    public async Task WindowsMultipartSelectionPreservesExactlyTheChosenFilesAndSharedProofs()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var exe = LocalGameInstallerTests.MakePe(root, "Archive/Games/setup.exe");
        var parts = Enumerable.Range(1, 3).Select(index => root.CreateFile($"Archive/Games/setup-{index}.bin", $"part {index}")).ToArray();
        var separate = LocalGameInstallerTests.MakePe(root, "Archive/Games/setup_new.exe");
        root.CreateFile("Archive/Games/setup_new-1.bin", "unrelated installer");
        root.CreateFile("Archive/Games/manual.pdf", "not an installer part");
        var preview = await store.InspectAsync(exe);
        Assert.Equal(LocalInstallPlatform.Windows, preview.Platform);
        Assert.Equal(parts.Select(file => Path.GetFileName(file)), preview.Candidates.Select(part => Path.GetFileName(part.File.Path)));
        Assert.All(preview.Candidates, part => Assert.True(part.Suggested));
        var added = await store.ImportAsync(Request(preview));
        Assert.Equal(4, added.FilesHashed);
        var view = Assert.IsType<LocalArchiveManifest>(await store.BrowseAsync());
        var set = Assert.Single(Assert.Single(view.Products).Packages);
        Assert.Equal("Games/setup.exe", set.Entry);
        Assert.Equal(parts.Select(file => "Games/" + Path.GetFileName(file)), set.Companions);
        Assert.Equal(4, view.Files.Length);
        Assert.Equal(7, Directory.EnumerateFiles(root.GetPath("Archive", "Games")).Count());
        foreach (var member in view.Files)
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(store.ArchiveFolder, member.Path)))), member.Sha256);

        var related = await store.InspectAsync(separate);
        var shared = await store.InspectCompanionsAsync([parts[0]]);
        var extra = await store.ImportAsync(Request(related, added.Product) with
        {
            Companions = [.. related.Candidates.Select(part => part.File), .. shared]
        });
        var after = Assert.IsType<LocalArchiveManifest>(await store.BrowseAsync());
        Assert.Equal(2, after.Index().Consumers["Games/setup-1.bin"]);
        Assert.Equal(6, after.Files.Length);
        var hasExtProof = view.Files[0].Observation != null;
        Assert.Equal(hasExtProof ? 2 : 3, extra.FilesHashed);
        Assert.All(parts, part => Assert.True(File.Exists(part)));
    }

    [Fact]
    public async Task VersionsAndAdditionalSoftwareUseExplicitProductIdentityAndKeepUnknownVersions()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var one = await AddAsync(store, Native(root, "Archive/ONE/setup.sh"), "Equal Name", "1.0");
        await AddAsync(store, Native(root, "Archive/TWO/setup.sh"), version: "1.2", product: one.Product);
        await AddAsync(store, Native(root, "Archive/THREE/setup.sh"), product: one.Product);
        await AddAsync(store, Native(root, "Archive/FOUR/setup.sh"), version: "1.2", product: one.Product);
        await AddAsync(store, Native(root, "Archive/Expansion/install.sh"), version: "Director's Cut", product: one.Product,
            type: LocalArchivePackageType.Expansion);
        await AddAsync(store, Native(root, "Archive/Patch/install.sh"), version: "Build 4711", product: one.Product,
            type: LocalArchivePackageType.Patch);
        await AddAsync(store, Native(root, "Archive/Patch/second.sh"), version: "2025-11-17", product: one.Product,
            type: LocalArchivePackageType.Patch);
        await AddAsync(store, Native(root, "Archive/Community/fix.sh"), product: one.Product, type: LocalArchivePackageType.Other);
        var identical = root.GetPath("Archive/FOUR/copy.sh");
        File.Copy(root.GetPath("Archive/FOUR/setup.sh"), identical);
        var two = await AddAsync(store, identical, "Equal Name");
        Assert.NotEqual(one.Product, two.Product);

        var manifest = Assert.IsType<LocalArchiveManifest>(await store.BrowseAsync());
        Assert.Equal(2, manifest.Products.Length);
        Assert.All(manifest.Products, product => Assert.Equal("Equal Name", product.Title));
        Assert.Equal(8, manifest.Products[0].Packages.Length);
        Assert.Null(manifest.Products[0].Packages[2].Version);
        Assert.Equal(2, manifest.Products[0].Packages.Count(package => package.Version == "1.2"));
        Assert.Equal(2, manifest.Products[0].Packages.Count(package => package.Type == LocalArchivePackageType.Patch));
        Assert.Equal(manifest.Files.Single(file => file.Path == "FOUR/setup.sh").Sha256,
            manifest.Files.Single(file => file.Path == "FOUR/copy.sh").Sha256);
        Assert.Equal(9, manifest.Files.Length);
        Assert.False(File.Exists(root.GetPath("retromind_tree.json")));
        Assert.False(File.Exists(root.GetPath("app_settings.json")));
        Assert.False(Directory.Exists(root.GetPath("Library")));
    }

    [Fact]
    public async Task ReimportRejectsDuplicateAndSameSizeReplacementEvenWithOriginalWriteTime()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/game/setup.sh");
        var product = await AddAsync(store, path);
        var manifest = ManifestPath(store);
        var current = File.ReadAllBytes(manifest);
        await Fails(AlreadyRegistered, () => AddAsync(store, path, "Other title", "Other version"));
        Assert.Equal(current, File.ReadAllBytes(manifest));
        var write = File.GetLastWriteTimeUtc(path);
        var changed = File.ReadAllText(path).Replace("fixture", "changed", StringComparison.Ordinal);
        File.WriteAllText(path, changed);
        File.SetLastWriteTimeUtc(path, write);
        await Fails(ChangedFile, () => AddAsync(store, path, product: product.Product));
        var oldEntry = LinuxFileSystemHelper.ReadEntryIdentity(path);
        var replacement = root.CreateFile("Archive/game/external.sh", changed);
        File.SetLastWriteTimeUtc(replacement, write);
        File.Move(replacement, path, overwrite: true);
        Assert.NotEqual(oldEntry, LinuxFileSystemHelper.ReadEntryIdentity(path));
        await Fails(ChangedFile, () => AddAsync(store, path, product: product.Product));
        Assert.Equal(current, File.ReadAllBytes(manifest));
        await AddAsync(store, Native(root, "Archive/another/setup.sh"), product: product.Product);
    }

    [Fact]
    public async Task ExplicitPartSelectionDoesNotAcceptKnownGapsOrSilentAmbiguity()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var exe = LocalGameInstallerTests.MakePe(root, "Archive/setup.exe");
        root.CreateFile("Archive/setup-2.bin");
        await Fails(MissingPart, () => AddAsync(store, exe));
        root.CreateFile("Archive/setup-1.bin");
        root.CreateFile("Archive/setup-01.bin");
        LocalGameInstallerTests.MakePe(root, "Archive/setup-1.exe");
        var preview = await store.InspectAsync(exe);
        Assert.Contains(preview.Candidates, candidate => !candidate.Suggested && candidate.File.Path == "setup-1.bin");
        await Fails(MissingPart, () => store.ImportAsync(Request(preview)));
        var manual = Request(preview) with
        {
            Companions = preview.Candidates.Where(part => part.File.Path != "setup-01.bin").Select(part => part.File).ToArray(),
            ConfirmedParts = true
        };
        await store.ImportAsync(manual);
        Assert.Equal(2, Assert.Single(Assert.Single((await store.BrowseAsync())!.Products).Packages).Companions.Length);
    }

    [Fact]
    public async Task MissingPartUnsupportedFormatOutsideFilesAndSymlinksAreRejected()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var outside = Native(root, "Outside/setup.sh");
        await Fails(OutsideArchive, () => AddAsync(store, outside));
        await Fails(UnsupportedInstaller, () => AddAsync(store, root.CreateFile("Archive/invalid.exe", "wrong content")));
        await Fails(UnsupportedInstaller, () => AddAsync(store, root.CreateFile("Archive/invalid.msi", "wrong content")));
        var link = root.GetPath("Archive/linked.sh");
        File.CreateSymbolicLink(link, outside);
        await Fails(UnsafeFile, () => AddAsync(store, link));
        Directory.CreateSymbolicLink(root.GetPath("Archive/linked"), root.GetPath("Outside"));
        await Fails(UnsafeFile, () => AddAsync(store, root.GetPath("Archive/linked/setup.sh")));
        var exe = LocalGameInstallerTests.MakePe(root, "Archive/setup.exe");
        var part = root.CreateFile("Archive/setup-1.bin");
        var request = Request(await store.InspectAsync(exe));
        File.Delete(part);
        await Fails(MissingFile, () => store.ImportAsync(request));
        Assert.Null(await store.BrowseAsync());
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("future")]
    [InlineData("traversal")]
    [InlineData("unknown-product")]
    [InlineData("unreadable")]
    public async Task DamagedOrUnknownManifestIsNeverOverwritten(string scenario)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var baseline = Native(root, "Archive/base.sh");
        await AddAsync(store, baseline);
        var path = ManifestPath(store);
        var content = File.ReadAllBytes(path);
        if (scenario == "unreadable")
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            try
            {
                if (!CanRead(path))
                    await Fails(Damaged, () => AddAsync(store, Native(root, "Archive/another.sh")));
            }
            finally { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        }
        else
        {
            var json = JsonNode.Parse(content)!;
            var expected = Damaged;
            switch (scenario)
            {
                case "future":
                    json["version"] = 42;
                    expected = FormatVersion;
                    break;
                case "traversal":
                    json["files"]![0]!["path"] = "../base.sh";
                    break;
                case "unknown-product":
                    json["products"]![0]!["id"] = Guid.Empty.ToString();
                    break;
            }
            File.WriteAllText(path, scenario == "damaged" ? "{not JSON" : json.ToJsonString());
            content = File.ReadAllBytes(path);
            await Fails(expected, () => store.BrowseAsync());
            await Fails(expected, () => AddAsync(store, Native(root, "Archive/another.sh")));
        }
        Assert.Equal(content, File.ReadAllBytes(path));
        Assert.True(File.Exists(baseline));
    }

    [Fact]
    public async Task FailedPublicationAndInterruptedProcessKeepPriorManifest()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var initial = await AddAsync(store, Native(root, "Archive/base.sh"));
        var next = Native(root, "Archive/next.sh");
        var snapshot = File.ReadAllBytes(ManifestPath(store));
        var failed = new LocalArchiveStore(root.RootPath, store.ArchiveFolder,
            () => throw new IOException("Synthetic out of space before publishing"));
        await Fails(CannotSave, () => AddAsync(failed, next, product: initial.Product));
        Assert.Equal(snapshot, File.ReadAllBytes(ManifestPath(store)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ManifestPath(store))!, "*.tmp"));

        await Probe(root, store.ArchiveFolder, "interrupt-save");
        Assert.Equal(snapshot, File.ReadAllBytes(ManifestPath(store)));
        using (var sparse = File.OpenWrite(Native(root, "Archive/in-flight.sh")))
            sparse.SetLength(20L * 1024 * 1024 * 1024);
        await Probe(root, store.ArchiveFolder, "interrupt-hash");
        Assert.Equal(snapshot, File.ReadAllBytes(ManifestPath(store)));
        var added = await AddAsync(store, next, product: initial.Product);
        Assert.Equal(initial.Product, added.Product);
    }

    [Fact]
    public async Task ConcurrentImporterAndFileReplacementCannotPublishAnUnverifiedPackage()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var initial = await AddAsync(store, Native(root, "Archive/first.sh"));
        var two = Native(root, "Archive/second.sh");
        var three = Native(root, "Archive/third.sh");
        using var staged = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var paused = new LocalArchiveStore(root.RootPath, store.ArchiveFolder, () =>
        {
            staged.Set();
            Assert.True(finish.Wait(TimeSpan.FromSeconds(10)));
        });
        var previous = File.ReadAllBytes(ManifestPath(store));
        var active = AddAsync(paused, two, product: initial.Product);
        try
        {
            Assert.True(staged.Wait(TimeSpan.FromSeconds(10)));
            await Fails(Busy, () => AddAsync(store, three, product: initial.Product));
            File.AppendAllText(two, "# external change");
        }
        finally { finish.Set(); }
        await Fails(ChangedFile, () => active);
        Assert.Equal(previous, File.ReadAllBytes(ManifestPath(store)));
        await AddAsync(store, three, product: initial.Product);
    }

    [Fact]
    public async Task CancellingAStreamingSparseFileCheckLeavesTheArchiveAndAllowsRetry()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var first = await AddAsync(store, Native(root, "Archive/base.sh"));
        var path = Native(root, "Archive/large.sh");
        const long logical = 20L * 1024 * 1024 * 1024;
        using (var stream = File.OpenWrite(path))
            stream.SetLength(logical);
        var snapshot = File.ReadAllBytes(ManifestPath(store));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        long checkedAt = 0;
        var selection = await store.InspectAsync(path);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ImportAsync(Request(selection, first.Product),
            new InlineProgress(state =>
            {
                if (state.Processed > 0 && state.Processed < logical)
                {
                    checkedAt = state.Processed;
                    cancel.Cancel();
                }
            }), cancel.Token));
        Assert.InRange(checkedAt, 1, logical - 1);
        Assert.Equal(snapshot, File.ReadAllBytes(ManifestPath(store)));
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        await AddAsync(store, path, product: first.Product);
        Console.WriteLine($"Sparse file: logical={logical} actual hash bytes before cancellation={checkedAt}");
    }

    [Fact]
    public async Task PrivateMount_LocalArchiveRejectsAForeignArchiveAndAcceptsARemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        var mount = root.CreateDirectory("Archive");
        var original = root.CreateDirectory("Original");
        var different = root.CreateDirectory("Foreign");
        var foreignProfile = root.CreateDirectory("ForeignProfile");
        var foreign = new LocalArchiveStore(foreignProfile, different);
        await AddAsync(foreign, Native(root, "Foreign/other.sh"));
        var spare = root.CreateDirectory("Spare");
        var store = new LocalArchiveStore(root.RootPath, mount);
        var attached = false;
        var spareAttached = false;
        try
        {
            Bind(original);
            var first = await AddAsync(store, Native(root, "Archive/base.sh"));
            Assert.True(StoreDirectoryDeletionHelper.IsWithinMountedLocation(original, Path.Combine(mount, "base.sh")));
            Assert.True(StoreDirectoryDeletionHelper.IsWithinMountedLocation(mount, Path.Combine(original, "base.sh")));
            Assert.False(StoreDirectoryDeletionHelper.IsWithinMountedLocation(different, Path.Combine(mount, "base.sh")));
            var oldMount = LinuxFileSystemHelper.ReadEntryIdentity(mount)!.Value.MountId;
            Unbind();
            await Fails(DifferentArchive, () => store.BrowseAsync());
            Bind(different);
            await Fails(DifferentArchive, () => store.BrowseAsync());
            Unbind();
            GogArchiveManifestTests.MountCommand("mount", "--bind", spare, spare);
            spareAttached = true;
            Bind(original);
            var newMount = LinuxFileSystemHelper.ReadEntryIdentity(mount)!.Value.MountId;
            Assert.NotEqual(oldMount, newMount);
            Assert.Equal(first.Product, Assert.Single((await store.BrowseAsync())!.Products).Id);
        }
        finally
        {
            if (attached)
                Unbind();
            if (spareAttached)
                GogArchiveManifestTests.MountCommand("umount", spare);
        }

        void Bind(string source)
        {
            GogArchiveManifestTests.MountCommand("mount", "--bind", source, mount);
            attached = true;
        }

        void Unbind()
        {
            GogArchiveManifestTests.MountCommand("umount", mount);
            attached = false;
        }
    }

    [Fact]
    public async Task PrivateMount_ReadOnlyLocalArchiveRetainsItsRegisteredPackages()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        var source = root.CreateDirectory("Source");
        var mount = root.CreateDirectory("Archive");
        var store = new LocalArchiveStore(root.RootPath, mount);
        GogArchiveManifestTests.MountCommand("mount", "--bind", source, mount);
        try
        {
            var first = await AddAsync(store, Native(root, "Archive/base.sh"));
            var next = Native(root, "Archive/patch.sh");
            var before = File.ReadAllBytes(ManifestPath(store));
            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,ro", mount);
            await Fails(CannotSave, () => AddAsync(store, next, product: first.Product));
            Assert.Equal(before, File.ReadAllBytes(ManifestPath(store)));
            Assert.Single((await store.BrowseAsync())!.Products);
            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,rw", mount);
            await AddAsync(store, next, product: first.Product);
        }
        finally { GogArchiveManifestTests.MountCommand("umount", mount); }
    }

    [Fact]
    public async Task BoundsAndStoreOverlapAreCheckedBeforeWritingMetadata()
    {
        using var root = new TemporaryDirectory();
        var provider = root.CreateDirectory("Spielearchiv");
        var forbidden = new LocalArchiveStore(root.RootPath, protectedRoots: [provider]);
        await Fails(ProviderOverlap, () => forbidden.PrepareFolderAsync());
        Assert.False(Directory.Exists(forbidden.ArchiveFolder));

        var store = Existing(root);
        await AddAsync(store, Native(root, "Archive/baseline.sh"));
        var path = ManifestPath(store);
        using (var large = File.OpenWrite(path))
            large.SetLength(LocalArchiveManifest.MaxBytes + 1);
        await Fails(ArchiveTooLarge, () => store.BrowseAsync());
        Assert.Equal(LocalArchiveManifest.MaxBytes + 1L, new FileInfo(path).Length);
    }

    internal static async Task<int> RunProbeAsync(string profile, string archive, string mode)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_OFFLINE_LOCAL_ARCHIVE") == "1")
            Assert.All(File.ReadLines("/proc/net/dev").Skip(2), line => Assert.Equal("lo", line.Split(':')[0].Trim()));
        if (mode == "transfer") return await RunTransferProbe(profile, archive);
        var store = new LocalArchiveStore(profile, archive, mode == "interrupt-save" ? () => Environment.Exit(73) : null);
        if (mode.StartsWith("removal-", StringComparison.Ordinal)) return await RemovalProbe(store, profile, mode);
        var manifest = (await store.BrowseAsync())!;
        if (mode == "read-links")
        {
            foreach (var package in manifest.Products.SelectMany(product => product.Packages))
                Console.WriteLine(JsonSerializer.Serialize(package.GameLink, LocalArchiveManifest.Json));
            return 0;
        }
        if (mode == "read")
        {
            var product = Assert.Single(manifest.Products);
            Console.WriteLine($"{manifest.Archive:N} {product.Id:N} {Assert.Single(product.Packages).Id:N}");
            return 0;
        }
        var preview = await store.InspectAsync(Path.Combine(archive, mode == "interrupt-hash" ? "in-flight.sh" : "next.sh"));
        var request = Request(preview, manifest.Products[0].Id);
        var progress = mode == "interrupt-hash" ? new InlineProgress(state =>
        {
            if (state.Processed > 0 && state.Processed < state.Total)
                Environment.Exit(74);
        }) : null;
        await store.ImportAsync(request, progress);
        return 2;
    }

    private static async Task<string[]> Probe(TemporaryDirectory root, string archive, string mode)
    {
        var process = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(LocalArchiveStoreTests).Assembly.Location, "--local-archive-probe", root.RootPath, archive, mode })
            process.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(process, TimeSpan.FromSeconds(25));
        Assert.True(code == (mode switch { "read" or "read-links" => 0, "interrupt-save" => 73, _ => 74 }), stderr + stdout);
        return stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    private static LocalArchiveStore Existing(TemporaryDirectory root) => new(root.RootPath, root.CreateDirectory("Archive"));
    private static string ManifestPath(LocalArchiveStore store) =>
        Path.Combine(store.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
    private static string Native(TemporaryDirectory root, string path) => root.CreateFile(path, "#!/bin/sh\n# fixture\nexit 0\n");

    private static async Task<LocalArchiveImportResult> AddAsync(LocalArchiveStore store, string path, string title = "Fixture",
        string? version = null, Guid? product = null, LocalArchivePackageType type = LocalArchivePackageType.MainGame) =>
        await store.ImportAsync(Request(await store.InspectAsync(path), product) with { Title = title, Version = version, Type = type });

    private static LocalArchiveImport Request(LocalArchiveSelection selection, Guid? product = null) =>
        new(selection, selection.Candidates.Where(part => part.Suggested).Select(part => part.File).ToArray(),
            product, "Fixture", LocalArchivePackageType.MainGame, "Install", null, null, false);

    private static async Task Fails(LocalArchiveFailure expected, Func<Task> act) =>
        Assert.Equal(expected, (await Assert.ThrowsAsync<LocalArchiveException>(act)).Failure);

    private static bool CanRead(string path)
    {
        try { using var file = File.OpenRead(path); return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed class InlineProgress(Action<LocalArchiveProgress> report) : IProgress<LocalArchiveProgress>
    {
        public void Report(LocalArchiveProgress value) => report(value);
    }
}
