using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed partial class ItchArchiveStoreTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 501L)]
    public async Task ImportsAnExistingPackageInPlaceOrCopiesItAsManualEvidence(bool inPlace, long? build)
    {
        using var root = new TemporaryDirectory();
        var archive = root.CreateDirectory("archive");
        var folder = root.CreateDirectory(inPlace ? "archive/Games/Collection/Author" : "external");
        var path = CreateZip(folder, "local package", "opaque");
        var bytes = File.ReadAllBytes(path);
        var store = new ItchArchiveStore(root.RootPath);
        var target = store.Configure(archive, true, new(), importExisting: inPlace);
        var settings = ArchiveSettings(target);
        var job = Order(ImportPlan(root, target, path, build));

        var published = await ImportAsync(store, root, job, settings);
        var entry = Assert.Single(new ItchArchiveStore(root.RootPath).List(settings, 2));
        Assert.Equal(ItchArchiveOrigin.Manual, entry.Receipt.Origin);
        Assert.Equal(build, entry.Receipt.BuildId);
        Assert.True(entry.Available);
        Assert.Equal(inPlace, entry.Receipt.InPlace);
        Assert.Equal(ItchArchiveStore.ManifestVersion, store.Browse(settings).Version);
        var stored = Path.Combine(archive, entry.Receipt.PackagePath);
        Assert.Equal(inPlace, stored == path);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(bytes, File.ReadAllBytes(stored));
        var recovered = await store.RecoverAsync(job, settings, default);
        Assert.Equal(published.Receipt, recovered?.Receipt);
        var reopened = store.OpenSource(entry.Source, 2, 17, build, "linux", settings);
        using var input = reopened.Input;
        Assert.False(input.Stream.CanWrite);
        Assert.Equal(entry.Receipt.Sha256, (await input.HashAsync(reopened.Package, null, default)).Sha256);
    }

    [Fact]
    public async Task ManualBindingChangesPreserveReceiptFileAndQueuedSourceAndRequireExplicitMerge()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory("archive/local"), "manual", "StrikeAlert-windows.zip");
        var product = Guid.NewGuid().ToString("N");
        var plan = ImportPlan(root, target, path) with { UploadId = null };
        plan = plan with { Archive = plan.Archive! with { Association = new(null), ManualVersion = "Christmas Edition" } };
        var job = Order(plan) with { StoreGameId = product };
        Assert.True(DownloadQueueStore.IsValid(job));
        await ImportAsync(store, root, job, settings);
        var entry = Assert.Single(store.List(settings));
        var stamp = LinuxFileSystemHelper.ReadEntryIdentity(path);
        var bytes = File.ReadAllBytes(path);
        Assert.Null(entry.Receipt.GameId);
        Assert.Null(entry.Receipt.UploadId);
        Assert.Equal(product, entry.ProductKey);
        Assert.Equal("Christmas Edition", entry.Receipt.DisplayVersion);
        Assert.Equal(entry.Receipt, (await ImportAsync(store, root, job with
            { Id = Guid.NewGuid(), StoreGameId = Guid.NewGuid().ToString("N") }, settings)).Receipt);
        var providerPath = CreateZip(root.CreateDirectory("archive/other"), "other", "other.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, providerPath)), settings);
        entry = Assert.Single(store.ListProduct(settings, product));
        Assert.Throws<ItchException>(() => store.SetAssociation(settings, entry, new(2), confirmMerge: false));
        store.SetAssociation(settings, entry, new(2, 17), confirmMerge: true);
        var updated = Assert.Single(new ItchArchiveStore(root.RootPath).ListProduct(settings, product));
        Assert.Equal(entry.Receipt, updated.Receipt);
        Assert.Equal("2", updated.DisplayProductKey);
        Assert.Equal(17L, updated.Association.UploadId);
        Assert.Equal(2, store.ListProduct(settings, "2", includeAssociated: true).Length);
        var opened = store.OpenSource(entry.Source, product, null, null, "linux", settings);
        using (opened.Input)
            Assert.Equal(entry.Receipt.Sha256, (await opened.Input.HashAsync(opened.Package, null, default)).Sha256);
        store.SetAssociation(settings, updated, new(null), confirmMerge: false);
        var cleared = Assert.Single(store.ListProduct(settings, product));
        Assert.Equal(entry.Receipt, cleared.Receipt);
        Assert.Equal(product, cleared.DisplayProductKey);
        Assert.Null(cleared.Association.GameId);
        Assert.Equal(stamp, LinuxFileSystemHelper.ReadEntryIdentity(path));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.True(cleared.Available);
    }

    [Fact]
    public async Task ImportDetectsDuplicatesAndConflictingAssociationsAndKeepsChangedUploadsAsSeparateGenerations()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var folder = root.CreateDirectory("archive/preserved");
        var firstPath = CreateZip(folder, "version one", "first.zip");
        var secondPath = CreateZip(folder, "version two", "second.zip");
        var first = Order(ImportPlan(root, target, firstPath));
        var second = Order(ImportPlan(root, target, secondPath));
        var original = await ImportAsync(store, root, first, settings);
        var duplicate = await ImportAsync(store, root, first with { Id = Guid.NewGuid() }, settings);
        Assert.Equal(original.Receipt, duplicate.Receipt);
        var conflicting = first with { Id = Guid.NewGuid(), StoreGameId = "3" };
        Assert.Equal(ItchFailure.ArchiveAssociationConflict,
            (await Assert.ThrowsAsync<ItchException>(() => ImportAsync(store, root, conflicting, settings))).Failure);
        var newer = await ImportAsync(store, root, second, settings);
        Assert.Equal(original.Receipt.UploadId, newer.Receipt.UploadId);
        Assert.NotEqual(original.Receipt.Sha256, newer.Receipt.Sha256);
        Assert.Equal(2, store.List(settings).Length);

        File.Delete(firstPath);
        CreateZip(folder, "version three", "first.zip");
        var substituted = first with { Id = Guid.NewGuid(), Itch = ImportPlan(root, target, firstPath) };
        Assert.Equal(ItchFailure.ArchiveAssociationConflict,
            (await Assert.ThrowsAsync<ItchException>(() => ImportAsync(store, root, substituted, settings))).Failure);
        Assert.Equal(2, store.List(settings).Length);
    }

    [Fact]
    public async Task OfflineSourceRejectsWrongAssociationTamperingAndAReplacedVolume()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var folder = root.CreateDirectory("archive/preserved");
        var path = CreateZip(folder, "source data", "untouched.zip");
        await ImportAsync(store, root, Order(ImportPlan(root, target, path)), settings);
        var entry = Assert.Single(store.List(settings));
        Assert.Equal(ItchFailure.ArchiveChanged,
            Assert.Throws<ItchException>(() => store.OpenSource(entry.Source, 3, 17, null, "linux", settings)).Failure);

        var leasePath = root.GetPath("archive/.retromind-itch-archive.lock");
        File.Delete(leasePath);
        var reopened = store.OpenSource(entry.Source, 2, 17, null, "linux", settings);
        using (var input = reopened.Input)
        {
            await input.HashAsync(reopened.Package, null, default);
            var bytes = File.ReadAllBytes(path);
            bytes[35] ^= 0x80;
            File.WriteAllBytes(path, bytes);
            Assert.Equal(ItchFailure.LocalSourceChanged, Assert.Throws<ItchException>(input.Verify).Failure);
        }
        Assert.False(File.Exists(leasePath));
        using (var input = store.OpenSource(entry.Source, 2, 17, null, "linux", settings).Input)
        {
            Assert.Equal(ItchFailure.InvalidPackage, (await Assert.ThrowsAsync<ItchException>(() =>
                input.HashAsync(reopened.Package, null, default))).Failure);
        }
        File.Delete(path);
        Assert.False(Assert.Single(store.List(settings)).Available);
        Assert.Equal(ItchFailure.LocalSourceUnavailable, Assert.Throws<ItchException>(() =>
            store.OpenSource(entry.Source, 2, 17, null, "linux", settings)).Failure);

        Directory.Move(root.GetPath("archive"), root.GetPath("disconnected"));
        Assert.Equal(ItchFailure.ArchiveMissing, Assert.Throws<ItchException>(() => store.List(settings)).Failure);
        var replacement = root.CreateDirectory("archive");
        File.Copy(root.GetPath("disconnected/" + ItchArchiveStore.MarkerName), Path.Combine(replacement, ItchArchiveStore.MarkerName));
        Assert.Equal(ItchFailure.ArchiveChanged, Assert.Throws<ItchException>(() => store.List(settings)).Failure);
    }

    [Theory]
    [InlineData(null, false, false, "Classic")]
    [InlineData(501L, false, false, "Wharf")]
    [InlineData(null, true, false, "External")]
    [InlineData(501L, false, true, "Manual")]
    public async Task ArchivesCompletePackagesWithDistinctEvidenceWithoutNeedingAMediaItem(long? build, bool external,
        bool manual, string expected)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var work = Work(root, "first");
        CreateZip(work.Path, "test");
        var plan = Plan(target, build) with { ExternalDownload = external };
        if (manual)
            plan = plan with { LocalSource = ItchLocalPackageSource.Capture(root.RootPath, Path.Combine(work.Path, "package"), true) };
        var job = Order(plan);
        Assert.True(DownloadQueueStore.IsValid(job));
        using var input = ItchPackageFile.Open(work, "package", manual);
        var digest = await input.HashAsync(null, null, default);
        var inode = input.Stamp.Identity.Inode;
        var evidence = new ItchArchiveEvidence(plan.Archive!.Offer,
            new(new string('F', 64), new string('A', 64), digest.Length));
        var archived = await store.PublishAsync(job, input, manual ? digest : digest with { ArchiveEvidence = evidence }, settings, default);

        Assert.Equal(expected, archived.Receipt.Origin.ToString());
        Assert.Equal(build, archived.Receipt.BuildId);
        Assert.Equal(2, archived.Receipt.GameId);
        Assert.Equal(digest.Sha256, archived.Receipt.Sha256);
        Assert.Equal(manual, archived.Receipt.Evidence.Validator == null);
        Assert.Equal(manual, File.Exists(Path.Combine(work.Path, "package")));
        using var savedPackage = archived.OpenPackage();
        Assert.Equal(!manual, savedPackage.Stamp.Identity.Inode == inode);
        Assert.Equal(digest.Sha256, (await savedPackage.HashAsync(archived.Receipt.Package, null, default)).Sha256);
        var entry = Assert.Single(store.List(settings));
        var offline = store.OpenSource(entry.Source, 2, 17, build, "linux", settings);
        using var offlineInput = offline.Input;
        Assert.Equal(archived.Receipt.Evidence, (await offlineInput.HashAsync(offline.Package, null, default)).ArchiveEvidence);
        Assert.False(Path.IsPathRooted(archived.Receipt.PackagePath));
        Assert.False(Directory.Exists(root.GetPath("Library", "itchio")));
    }

    [Fact]
    public async Task KeepsBothClassicGenerationsWhenTheUploadIdIsUnchanged()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var plan = Plan(target);
        var first = await Publish("first", "old bytes");
        var second = await Publish("second", "new bytes");

        var manifest = store.Browse(settings);
        Assert.Equal(2, manifest.Packages.Length);
        Assert.Equal(first.Receipt.UploadId, second.Receipt.UploadId);
        Assert.NotEqual(first.Receipt.Generation, second.Receipt.Generation);
        Assert.NotEqual(first.Receipt.Sha256, second.Receipt.Sha256);
        Assert.True(File.Exists(root.GetPath("archive", first.Receipt.PackagePath)));
        Assert.True(File.Exists(root.GetPath("archive", second.Receipt.PackagePath)));

        async Task<ItchArchiveStore.Published> Publish(string folder, string contents)
        {
            var work = Work(root, folder);
            CreateZip(work.Path, contents);
            using var input = ItchPackageFile.Open(work, "package");
            return await store.PublishAsync(Order(plan), input, await input.HashAsync(null, null, default), settings, default);
        }
    }

    [Fact]
    public async Task RefusesIncompletePackagesAndPreservesAnExistingGenerationPath()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var plan = Plan(target);
        var incomplete = Work(root, "incomplete");
        CreateZip(incomplete.Path, "bad");
        using (var truncated = File.OpenWrite(Path.Combine(incomplete.Path, "package")))
            truncated.SetLength(truncated.Length - 13);
        using var bad = ItchPackageFile.Open(incomplete, "package");
        var badHash = await bad.HashAsync(null, null, default);
        var failure = await Record.ExceptionAsync(() => store.PublishAsync(Order(plan), bad, badHash, settings, default));
        Assert.True(failure is ItchException or InvalidDataException or EndOfStreamException);
        Assert.Empty(store.Browse(settings).Packages);

        var job = Order(plan);
        var path = ItchArchiveMetadata.PackagePath(plan.Archive!.Title, 2, job.Id, ItchArchiveFormat.Zip);
        var occupied = root.CreateFile("archive/" + path, "existing user file");
        var work = Work(root, "valid");
        CreateZip(work.Path, "good");
        using var good = ItchPackageFile.Open(work, "package");
        var goodHash = await good.HashAsync(null, null, default);
        Assert.Equal(ItchFailure.TargetOccupied,
            (await Assert.ThrowsAsync<ItchException>(() => store.PublishAsync(job, good, goodHash, settings, default))).Failure);
        Assert.Equal("existing user file", File.ReadAllText(occupied));
        Assert.Empty(store.Browse(settings).Packages);
    }

    [Fact]
    public async Task ReopensAFullWharfArchiveAfterBeingKilledBeforeOrAfterPublication()
    {
        foreach (var beforePublication in new[] { true, false })
        {
            using var root = new TemporaryDirectory();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var (store, settings, target) = Configure(root);
            var job = Order(Plan(target, 501));
            var work = Work(root, "job");
            CreateZip(work.Path, "interrupted build");
            var fixture = root.CreateFile("archive-fixture.json", JsonSerializer.Serialize(new Fixture(job, settings, beforePublication)));
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { typeof(ItchArchiveStoreTests).Assembly.Location, "--itch-archive-probe", root.RootPath, fixture })
                start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            try
            {
                var stage = await child.StandardOutput.ReadLineAsync(timeout.Token);
                if (stage == null)
                    Assert.Fail(await child.StandardError.ReadToEndAsync(timeout.Token));
                Assert.Equal("checkpoint", stage);
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(timeout.Token);
            }
            Assert.Empty(store.Browse(settings).Packages);
            Assert.False(File.Exists(Path.Combine(work.Path, "package")));
            var recovered = Assert.IsType<ItchArchiveStore.Published>(await store.RecoverAsync(job, settings, default));
            Assert.Equal(501L, recovered.Receipt.BuildId);
            Assert.Equal(ItchArchiveOrigin.Wharf, recovered.Receipt.Origin);
            Assert.Equal(job.Id, Assert.Single(store.Browse(settings).Packages).Generation);
            Assert.Equal(recovered.Receipt, (await store.RecoverAsync(job, settings, default))!.Receipt);
        }
    }

    [Fact]
    public async Task CopiesAcrossVolumesOnceAndResumesAStoppedCopyWithoutPublishingIt()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (runtime == null || !Directory.Exists(runtime))
            return;
        using var root = new TemporaryDirectory();
        var medium = Path.Combine(runtime, "retromind-itch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(medium);
        try
        {
            var (store, settings, target) = Configure(root, medium);
            var work = Work(root, "copy");
            if (work.Entry.MountId == store.Open(target, settings).Entry.MountId)
                return;
            CreateZip(work.Path, "copy");
            var job = Order(Plan(target));
            using var source = ItchPackageFile.Open(work, "package");
            var package = await source.HashAsync(null, null, default);
            var outOfSpace = new ItchArchiveStore(root.RootPath, _ => 0);
            Assert.Equal(ItchFailure.ArchiveSpace, (await Assert.ThrowsAsync<ItchException>(() =>
                outOfSpace.PublishAsync(job, source, package, settings, default))).Failure);
            Assert.Empty(store.Browse(settings).Packages);
            var interrupted = await Assert.ThrowsAsync<IOException>(() => store.PublishAsync(job, source, package, settings, default,
                afterCopyStarted: () => throw new IOException("Simulated interruption during archive copy.")));
            Assert.Contains("interruption", interrupted.Message);
            Assert.Null(await store.RecoverAsync(job, settings, default));
            Assert.Empty(store.Browse(settings).Packages);
            var completed = await store.PublishAsync(job, source, package, settings, default);
            Assert.Equal(package.Sha256, completed.Receipt.Sha256);
            Assert.True(File.Exists(Path.Combine(work.Path, "package")));
            Assert.Single(store.Browse(settings).Packages);
        }
        finally { Directory.Delete(medium, recursive: true); }
    }

    [Fact]
    public void RefusesAMissingOrReplacedVolumeEvenWithACopiedMarker()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        Directory.Move(root.GetPath("archive"), root.GetPath("previous-archive"));
        Assert.Equal(ItchFailure.ArchiveMissing, Assert.Throws<ItchException>(() => store.Open(target, settings)).Failure);
        var newPath = root.CreateDirectory("archive");
        foreach (var file in Directory.EnumerateFiles(root.GetPath("previous-archive")))
            File.Copy(file, Path.Combine(newPath, Path.GetFileName(file)));
        Assert.Equal(ItchFailure.ArchiveChanged, Assert.Throws<ItchException>(() => store.Open(target, settings)).Failure);
    }

    [Fact]
    public async Task StoresScopedValidatorHashesAndOmitsCredentialsAndArtifactUrls()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var work = Work(root, "sanitized");
        CreateZip(work.Path, "archive");
        var unsafeLabel = "https://download.itch.io/signed?token=TOKEN_SENTINEL";
        var offer = ItchArchiveOffer.From(new(17, null, "classic.zip", 10, "1.0", true, false, ItchUploadStatus.Ready, unsafeLabel));
        var plan = Plan(target);
        plan = plan with { Archive = plan.Archive! with { Offer = offer } };
        using var input = ItchPackageFile.Open(work, "package");
        var package = await input.HashAsync(null, null, default);
        var saved = await store.PublishAsync(Order(plan), input, package with
        {
            ArchiveEvidence = new(offer, new(new string('5', 64), new string('7', 64), package.Length))
        }, settings, default);
        var json = File.ReadAllText(Path.Combine(saved.Directory.Path, "receipt.json")) +
                   File.ReadAllText(root.GetPath("archive", ".retromind-itch-archive.json"));
        Assert.DoesNotContain("TOKEN_SENTINEL", json);
        Assert.DoesNotContain("https://", json);
        Assert.DoesNotContain(plan.Session.ToString(), json);
        Assert.Null(saved.Receipt.Evidence.Offer.DisplayName);
        Assert.NotNull(saved.Receipt.Evidence.Validator);
    }

    private sealed record Fixture(DownloadJob Job, DownloadSettings Settings, bool BeforePublication);

    internal static async Task<int> RunArchiveProbeAsync(string directory, string fixture)
    {
        var root = Path.GetFullPath(directory);
        if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(root).StartsWith("retromind-tests-", StringComparison.Ordinal) ||
            fixture != Path.Combine(root, "archive-fixture.json"))
            return 2;
        var inputs = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(fixture))!;
        var store = new ItchArchiveStore(root);
        var work = StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(root, "job"));
        using var source = ItchPackageFile.Open(work, "package");
        var package = await source.HashAsync(null, null, default);
        await store.PublishAsync(inputs.Job, source, package, inputs.Settings, default,
            afterPublish: inputs.BeforePublication ? null : Stop,
            beforePublish: inputs.BeforePublication ? Stop : null);
        return 2;

        static void Stop()
        {
            Console.WriteLine("checkpoint");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
    }

    internal static (ItchArchiveStore Store, DownloadSettings Settings, ItchArchiveTarget Target) Configure(
        TemporaryDirectory root, string? external = null)
    {
        var path = external ?? root.CreateDirectory("archive");
        var store = new ItchArchiveStore(root.RootPath);
        var target = store.Configure(path, true, new());
        return (store, ArchiveSettings(target), target);
    }

    private static DownloadSettings ArchiveSettings(ItchArchiveTarget target) => new()
    {
        ItchArchiveDirectory = target.Path, ItchArchiveIdentity = target.Id,
        ItchArchiveInode = target.Inode, ItchArchiveFileSystem = target.FileSystem
    };

    internal static ItchDownloadPlan ImportPlan(TemporaryDirectory root, ItchArchiveTarget target, string path, long? build = null) =>
        new(0, Guid.Empty, 17, build, Guid.Empty, 0, 0, 0, null,
            SharedStagingOnly: true, LocalSource: ItchLocalPackageSource.Capture(root.RootPath, path, true),
            Archive: new(target, "Readable Game", new(Path.GetFileName(path), null, null, "1.3", null), Only: true, Import: true));

    private static async Task<ItchArchiveStore.Published> ImportAsync(ItchArchiveStore store, TemporaryDirectory root,
        DownloadJob job, DownloadSettings settings)
    {
        using var input = job.Itch!.LocalSource!.Open(root.RootPath);
        var package = await input.HashAsync(null, null, default);
        return await store.PublishAsync(job, input, package, settings, default);
    }

    internal static ItchDownloadPlan Plan(ItchArchiveTarget target, long? build = null)
    {
        var upload = new ItchUpload(17, build, "game.zip", 42, "1.3", true, false, ItchUploadStatus.Ready, "Linux", "linux");
        return ItchDownloadPlan.ForArchive(new(1, Guid.NewGuid(), upload, "linux"),
            new(target, "Readable Game", ItchArchiveOffer.From(upload), Only: true));
    }

    internal static DownloadJob Order(ItchDownloadPlan plan) => new(Guid.NewGuid(), "archive_game", DownloadStore.Itch,
        DownloadKind.OfflineInstaller, "", false, false, false, DownloadState.Queued, Platform: "linux", StoreGameId: "2", Itch: plan);

    private static StoreDirectoryDeletionHelper.DirectoryIdentity Work(TemporaryDirectory root, string name) =>
        StoreDirectoryDeletionHelper.CaptureDirectory(root.CreateDirectory(name));

    internal static string CreateZip(string directory, string contents, string name = "package")
    {
        var path = Path.Combine(directory, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry("game.sh").Open());
        writer.Write("#!/bin/sh\necho " + contents + "\n");
        return path;
    }
}
