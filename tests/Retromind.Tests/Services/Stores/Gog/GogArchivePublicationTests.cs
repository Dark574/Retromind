using System.IO.Pipes;
using Microsoft.Win32.SafeHandles;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task FlatArchiveSynchronizesDataNamesAndMetadataBeforeReleasingQueueStaging(int parts, bool conflict)
    {
        using var fixture = await PublicationFixture.CreateAsync(parts);
        var destination = conflict ? GogInstallerArchive.GetConflictDirectory(fixture.Archive, fixture.Package) : fixture.Archive;
        if (conflict)
            fixture.Root.CreateFile(Path.GetRelativePath(fixture.Root.RootPath, Path.Combine(fixture.Archive, "setup.sh")), "different files");
        var expected = fixture.Staged.DownloadedFiles.Select(File.ReadAllText).ToArray();
        using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("No HTTP expected.")));
        var installer = CreateService(http);
        var steps = new List<(GogArchivePublicationStep Step, string Path)>();
        installer.ArchivePublicationCheckpoint = (step, path) =>
        {
            steps.Add((step, path));
            if (step != GogArchivePublicationStep.ReleasingStaging)
                return;
            Assert.All(fixture.Staged.DownloadedFiles, file => Assert.True(File.Exists(file)));
            Assert.True(GogInstallerPayload.HasArchiveRetry(fixture.Stage));
            Assert.Contains((GogArchivePublicationStep.Durable, destination), steps);
        };

        Assert.Equal(destination, await installer.ArchivePackageAsync(fixture.Package, fixture.Archive, fixture.Staged,
            default, releaseQueueStaging: true, archiveVolume: fixture.Volume));

        Assert.False(Directory.Exists(fixture.Stage));
        Assert.Equal(expected, fixture.Staged.DownloadedFiles.Select(file => File.ReadAllText(Path.Combine(destination, Path.GetFileName(file)))));
        var firstPart = steps.FindIndex(step => step.Step == GogArchivePublicationStep.PartPublished);
        Assert.Equal(parts, steps.Take(firstPart).Count(step => step.Step == GogArchivePublicationStep.SyncFile));
        var lastPart = steps.FindLastIndex(step => step.Step == GogArchivePublicationStep.PartPublished);
        var metadata = steps.FindIndex(step => step.Step == GogArchivePublicationStep.MetadataPublished);
        Assert.Contains((GogArchivePublicationStep.SyncDirectory, destination), steps.Skip(lastPart + 1).Take(metadata - lastPart - 1));
        Assert.Contains((GogArchivePublicationStep.SyncDirectory, destination), steps.Skip(metadata + 1));
        Assert.Contains((GogArchivePublicationStep.SyncDirectory, fixture.Volume.Root), steps.Skip(metadata + 1));
        Assert.Contains((GogArchivePublicationStep.SyncDirectory, fixture.Root.RootPath), steps.Skip(metadata + 1));
        Assert.Equal(GogArchivePublicationStep.ReleasingStaging, steps.Last().Step);
        if (conflict)
            Assert.Equal("different files", File.ReadAllText(Path.Combine(fixture.Archive, "setup.sh")));
    }

    [Theory]
    [InlineData("data-sync", 0)]
    [InlineData("copy-space", 0)]
    [InlineData("part-cancel", 1)]
    [InlineData("directory-sync", 3)]
    [InlineData("metadata-sync", 3)]
    [InlineData("release-cancel", 3)]
    public async Task FailedPublicationRetainsTheLastStagedCopyAndRetryReusesAlreadyPublishedParts(string scenario, int visibleParts)
    {
        using var fixture = await PublicationFixture.CreateAsync(3);
        using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("No HTTP expected.")));
        using var stop = new CancellationTokenSource();
        var installer = CreateService(http);
        var metadataPublished = false;
        installer.ArchivePublicationCheckpoint = (step, path) =>
        {
            if (step == GogArchivePublicationStep.MetadataPublished)
                metadataPublished = true;
            if (scenario == "copy-space" && step == GogArchivePublicationStep.CopyFile)
                throw new GogInsufficientDiskSpaceException(path, 100, 0);
            if (scenario == "data-sync" && step == GogArchivePublicationStep.SyncFile ||
                scenario == "directory-sync" && step == GogArchivePublicationStep.SyncDirectory ||
                scenario == "metadata-sync" && step == GogArchivePublicationStep.SyncDirectory && metadataPublished)
                throw new IOException("Simulated fsync failure.");
            if (scenario == "part-cancel" && step == GogArchivePublicationStep.PartPublished ||
                scenario == "release-cancel" && step == GogArchivePublicationStep.ReleasingStaging)
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
        };

        var error = await Record.ExceptionAsync(() => installer.ArchivePackageAsync(fixture.Package, fixture.Archive,
            fixture.Staged, stop.Token, releaseQueueStaging: true, archiveVolume: fixture.Volume));
        Assert.NotNull(error);
        if (scenario.EndsWith("-sync", StringComparison.Ordinal))
            Assert.IsType<GogArchiveDurabilityException>(error);
        if (scenario == "copy-space")
            Assert.IsType<GogInsufficientDiskSpaceException>(error);
        if (scenario.EndsWith("-cancel", StringComparison.Ordinal))
            Assert.IsAssignableFrom<OperationCanceledException>(error);

        var alreadyPublished = fixture.Staged.DownloadedFiles.Select(file => Path.Combine(fixture.Archive, Path.GetFileName(file)))
            .Where(File.Exists).ToDictionary(path => path, path => LinuxFileSystemHelper.ReadEntryIdentity(path));
        Assert.Equal(visibleParts, alreadyPublished.Count);
        Assert.All(fixture.Staged.DownloadedFiles, path => Assert.True(File.Exists(path)));
        var restarted = CreateService(http);
        Assert.Equal(GogStagingCleanupStatus.Retained, (await restarted.DeleteInstalledQueuedStagingAsync(fixture.Package)).Status);
        Assert.All(fixture.Staged.DownloadedFiles, path => Assert.True(File.Exists(path)));
        var copied = new List<string>();
        restarted.ArchivePublicationCheckpoint = (step, path) =>
        {
            if (step == GogArchivePublicationStep.PartPublished) copied.Add(path);
        };
        var local = await GogInstallerPayload.VerifyAsync(fixture.Package, fixture.Stage, fixture.Staged.LocalPayload!.Revision, default);
        Assert.NotNull(local);
        await restarted.ArchivePackageAsync(fixture.Package, fixture.Archive, fixture.Staged with { LocalPayload = local },
            default, releaseQueueStaging: true, archiveVolume: GogArchiveVolume.Validate(new DownloadSettings()));
        Assert.Equal(3 - visibleParts, copied.Count);
        Assert.All(alreadyPublished, entry => Assert.Equal(entry.Value, LinuxFileSystemHelper.ReadEntryIdentity(entry.Key)));
        Assert.False(Directory.Exists(fixture.Stage));
    }

    [Fact]
    public async Task ReservedCompleteStagingWithoutItsLocalReceiptCannotBeReplacedAutomatically()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var package = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Game", "1",
            [new GogInstallerDownloadFile("https://unused.invalid/", "setup.sh", 4)]);
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        GogInstallerPayload.ReserveArchiveRetry(staging);
        var file = Path.Combine(staging, "setup.sh");
        File.WriteAllText(file, "keep");
        using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("No HTTP expected.")));
        var installer = CreateService(http);

        var error = await Assert.ThrowsAsync<GogArchivePublicationDeferred>(() =>
            installer.DownloadInstallerPackageAsync(package, staging, ct: default));
        Assert.Equal(DownloadReason.GogArchiveStagingProtected, error.Reason);
        Assert.Equal("keep", File.ReadAllText(file));
        Assert.Equal(GogStagingCleanupStatus.Retained, (await installer.DeleteInstalledQueuedStagingAsync(package)).Status);
    }

    [Theory]
    [InlineData(0, DownloadReason.GogArchiveDurabilityUnconfirmed)]
    [InlineData(5, DownloadReason.GogArchiveIoError)]
    [InlineData(28, DownloadReason.ArchiveSpace)]
    [InlineData(30, DownloadReason.GogArchiveReadOnly)]
    public async Task OfflineQueueRestartsAfterASyncFailureAndReusesVerifiedStagingWithoutDownloading(int errno, object reason)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var downloads = 0;
        using var http = new HttpClient(new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => TokenResponse(),
            "/products/123" => ProductResponse("https://api.gog.com/first"),
            "/first" => JsonResponse("""{"downlink":"https://cdn.gog.test/setup.sh"}"""),
            "/setup.sh" => ++downloads == 1 ? BytesResponse("game"u8.ToArray()) :
                throw new InvalidOperationException("The verified installer must not be downloaded again."),
            _ => throw new InvalidOperationException("Unexpected API fixture request.")
        }));
        var settings = new DownloadSettings();
        var original = await CreateAuthenticatedServiceAsync(http);
        original.ArchivePublicationCheckpoint = (step, _) =>
        {
            if (step == GogArchivePublicationStep.SyncDirectory)
                throw errno == 0 ? new IOException("Simulated archive directory sync failure.")
                    : new IOException("Simulated native archive directory sync failure.", errno);
        };
        var job = new DownloadJob(Guid.NewGuid(), "fixture", DownloadStore.Gog, DownloadKind.OfflineInstaller, "",
            false, false, false, DownloadState.Queued, StoreGameId: "123", Platform: "linux");
        var first = await Run(original, job);
        Assert.Equal(DownloadState.Failed, first.State);
        Assert.Equal(reason, first.Reason);
        Assert.True(first.PayloadReady);
        Assert.NotNull(first.PayloadRevision);
        var package = (await original.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux, default))!;
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        Assert.Equal(first.PayloadRevision, GogInstallerPayload.ReadArchiveRetryRevision(staging));
        Assert.Equal("game", File.ReadAllText(Path.Combine(staging, "setup.sh")));

        var queueFile = root.GetPath("queue", "downloads.json");
        using (var queue = new DownloadQueueStore(queueFile))
        {
            queue.Load();
            queue.Save([job with { State = first.State, Reason = first.Reason, Revision = first.ResolvedRevision!,
                PayloadReady = first.PayloadReady, PayloadRevision = first.PayloadRevision }], isPaused: false);
        }
        var restarted = await CreateAuthenticatedServiceAsync(http);
        Assert.Equal(GogStagingCleanupStatus.Retained, (await restarted.DeleteInstalledQueuedStagingAsync(package)).Status);
        using var reopened = new DownloadQueueStore(queueFile);
        var restored = Assert.Single(reopened.Load().Jobs);
        var completed = await Run(restarted, restored with { State = DownloadState.Queued, Reason = DownloadReason.None });
        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.Equal(1, downloads);
        Assert.False(GogInstallerPayload.HasArchiveRetry(staging));
        Assert.False(File.Exists(Path.Combine(staging, "setup.sh")));

        Task<DownloadOutcome> Run(GogInstallService installer, DownloadJob queued) => new GogQueuedDownloadService(installer)
            .DownloadAsync(new(queued, settings, false, _ => { }, () => true), "123", GogInstallPlatform.Linux,
                null, null, default);
    }

    [Fact]
    public void StrictFileSyncReportsFilesystemsThatRejectTheOperation()
    {
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In);
        using var handle = new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(), ownsHandle: false);
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1);

        var exception = Assert.Throws<GogArchiveDurabilityException>(() =>
            GogArchivePublication.FlushFile(stream, "isolated pipe", null));
        Assert.Contains("errno 22", exception.InnerException!.Message); // EINVAL on Linux pipes.
    }

    [Fact]
    public async Task ExistingVerifiedArchiveIsSynchronizedWithoutCopyingOrReleasingRetryStagingOnFailure()
    {
        using var fixture = await PublicationFixture.CreateAsync(3);
        await GogInstallerArchive.PublishAsync(fixture.Archive, fixture.Package, fixture.Staged, default, fixture.Volume);
        var files = fixture.Staged.DownloadedFiles.Select(file => Path.Combine(fixture.Archive, Path.GetFileName(file)))
            .Append(GogInstallerArchive.GetFlatPackageMarker(fixture.Archive, fixture.Package)).ToArray();
        foreach (var file in files)
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
        var identities = files.ToDictionary(file => file, file => LinuxFileSystemHelper.ReadEntryIdentity(file));
        using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("No HTTP expected.")));
        var installer = CreateService(http);
        installer.ArchivePublicationCheckpoint = (step, _) =>
        {
            Assert.NotEqual(GogArchivePublicationStep.PartPublished, step);
            if (step == GogArchivePublicationStep.SyncDirectory)
                throw new IOException("Directory sync failed.");
        };
        var revision = fixture.Staged.LocalPayload!.Revision;
        await Assert.ThrowsAsync<GogArchiveDurabilityException>(() => installer.FindVerifiedArchiveAsync(fixture.Package,
            fixture.Archive, null, default, revision, fixture.Volume, confirmDurability: true));
        Assert.True(GogInstallerPayload.HasArchiveRetry(fixture.Stage));
        Assert.All(fixture.Staged.DownloadedFiles, path => Assert.True(File.Exists(path)));

        installer.ArchivePublicationCheckpoint = null;
        var ready = await installer.FindVerifiedArchiveAsync(fixture.Package, fixture.Archive, null, default, revision,
            fixture.Volume, confirmDurability: true);
        Assert.Equal((fixture.Archive, revision), ready);
        await installer.ReleaseConfirmedQueuedArchiveAsync(fixture.Package, revision);
        Assert.All(fixture.Staged.DownloadedFiles, path => Assert.False(File.Exists(path)));
        Assert.False(GogInstallerPayload.HasArchiveRetry(fixture.Stage));
        Assert.All(files, file =>
        {
            Assert.Equal(identities[file], LinuxFileSystemHelper.ReadEntryIdentity(file));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(file));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateMount_ReadOnlyOrVolatileArchiveRetainsTheVerifiedSource(bool volatileStorage)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = await PublicationFixture.CreateAsync(1);
        var archive = Directory.CreateDirectory(fixture.Volume.Root).FullName;
        var backing = fixture.Root.CreateDirectory("mount-source");
        using var mount = new MountedFixture(archive, volatileStorage ? "tmpfs" : null, volatileStorage ? "none" : backing);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = archive });
        var volume = GogArchiveVolume.Validate(settings);
        if (!volatileStorage)
            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,ro", archive);

        var error = await Assert.ThrowsAnyAsync<IOException>(() => GogInstallerArchive.PublishAsync(fixture.Archive,
            fixture.Package, fixture.Staged, default, volume));
        Assert.All(fixture.Staged.DownloadedFiles, path => Assert.True(File.Exists(path)));
        Assert.True(GogInstallerPayload.HasArchiveRetry(fixture.Stage));
        Assert.False(GogInstallerArchive.HasFlatPackageMarker(fixture.Archive, fixture.Package));
        if (!volatileStorage)
        {
            Assert.Equal(DownloadReason.GogArchiveReadOnly, GogArchivePublication.StorageFailure(error));
            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,rw", archive);
            using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("No HTTP expected.")));
            var installer = CreateService(http);
            await installer.ArchivePackageAsync(fixture.Package, fixture.Archive, fixture.Staged, default,
                releaseQueueStaging: true, archiveVolume: volume);
            Assert.True(GogInstallerArchive.HasFlatPackageMarker(fixture.Archive, fixture.Package));
            Assert.False(GogInstallerPayload.HasArchiveRetry(fixture.Stage));
        }
    }

    [Fact]
    public async Task PrivateMount_ReadOnlyTransitionDuringMultipartCopyKeepsTheStaging()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = await PublicationFixture.CreateAsync(3);
        var archive = Directory.CreateDirectory(fixture.Volume.Root).FullName;
        using var mount = new MountedFixture(archive, null, fixture.Root.CreateDirectory("mount-source"));
        var volume = GogArchiveVolume.Validate(GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = archive }));
        var copied = 0;
        var error = await Assert.ThrowsAnyAsync<IOException>(() => GogInstallerArchive.PublishAsync(fixture.Archive,
            fixture.Package, fixture.Staged, default, volume, checkpoint: (step, _) =>
            {
                if (step == GogArchivePublicationStep.CopyFile && ++copied == 2)
                    GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,ro", archive);
            }));
        Assert.Equal(2, copied);
        Assert.Equal(DownloadReason.GogArchiveReadOnly, GogArchivePublication.StorageFailure(error));
        Assert.True(GogInstallerPayload.HasArchiveRetry(fixture.Stage));
        Assert.All(fixture.Staged.DownloadedFiles, path => Assert.True(File.Exists(path)));
        Assert.False(GogInstallerArchive.HasFlatPackageMarker(fixture.Archive, fixture.Package));

        GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,rw", archive);
        using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("No HTTP expected.")));
        await CreateService(http).ArchivePackageAsync(fixture.Package, fixture.Archive, fixture.Staged, default,
            releaseQueueStaging: true, archiveVolume: volume);
        Assert.True(GogInstallerArchive.HasFlatPackageMarker(fixture.Archive, fixture.Package));
        Assert.False(Directory.Exists(fixture.Stage));
    }

    private sealed class PublicationFixture(TemporaryDirectory root, EnvironmentVariableScope environment,
        GogInstallerPackage package, GogDownloadedInstallerPackage staged) : IDisposable
    {
        internal TemporaryDirectory Root { get; } = root;
        internal GogInstallerPackage Package { get; } = package;
        internal GogDownloadedInstallerPackage Staged { get; } = staged;
        internal GogArchiveVolume Volume { get; } = GogArchiveVolume.Validate(new DownloadSettings());
        internal string Archive { get; } = GogInstallerArchive.GetPackageDirectory(new DownloadSettings(), package);
        internal string Stage => Staged.StagingDirectory;

        internal static async Task<PublicationFixture> CreateAsync(int parts)
        {
            var root = new TemporaryDirectory();
            var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
            var names = Enumerable.Range(0, parts).Select(part => part == 0 ? "setup.sh" : $"setup-{part}.bin").ToArray();
            var package = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Game", "1",
                names.Select(name => new GogInstallerDownloadFile("https://unused.invalid/", name, name.Length)).ToArray());
            var staging = Directory.CreateDirectory(GogInstallerArchive.GetStagingDirectory(package)).FullName;
            var files = names.Select(name => Path.Combine(staging, name)).ToArray();
            foreach (var path in files)
                await File.WriteAllTextAsync(path, Path.GetFileName(path));
            var payload = await GogInstallerPayload.CaptureAsync(package, staging, default);
            payload.Write(staging);
            GogInstallerPayload.RememberArchiveRetry(staging, payload.Revision);
            return new(root, environment, package, new(staging, files[0], files) { LocalPayload = payload });
        }

        public void Dispose()
        {
            environment.Dispose();
            Root.Dispose();
        }
    }
}
