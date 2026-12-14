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

public sealed class ItchArchiveStoreTests
{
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
        Assert.Single(store.Browse(settings).Packages);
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
        return (store, new()
        {
            ItchArchiveDirectory = target.Path, ItchArchiveIdentity = target.Id, ItchArchiveInode = target.Inode, ItchArchiveFileSystem = target.FileSystem
        }, target);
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
