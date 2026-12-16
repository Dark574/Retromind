using System.Diagnostics;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveVolumeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateMount_FullVolumeDoesNotLeavePartialConfirmationMarker(bool restart)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var archive = root.CreateDirectory("Archive");
        GogArchiveManifestTests.MountCommand("mount", "-t", "tmpfs", "-o", "size=64k", "none", archive);
        try
        {
            var filler = Path.Combine(archive, "filler");
            File.WriteAllBytes(filler, new byte[64 * 1024]);
            var settings = new DownloadSettings { GogArchiveDirectory = archive };
            var failure = Assert.ThrowsAny<IOException>(() => GogArchiveVolume.Confirm(settings));
            Assert.Equal(DownloadReason.ArchiveSpace, GogArchivePublication.StorageFailure(failure));
            Assert.False(File.Exists(Path.Combine(archive, GogArchiveVolume.MarkerName)));
            Assert.Equal(new[] { "filler" }, Directory.EnumerateFileSystemEntries(archive).Select(Path.GetFileName));
            File.Delete(filler);
            if (restart)
            {
                var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
                {
                    UseShellExecute = false, RedirectStandardError = true
                };
                start.ArgumentList.Add(typeof(GogArchiveVolumeTests).Assembly.Location);
                start.ArgumentList.Add("--gog-archive-confirm-probe");
                start.ArgumentList.Add(root.RootPath);
                start.ArgumentList.Add(archive);
                using var process = Process.Start(start)!;
                try
                {
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        await process.WaitForExitAsync();
                    }
                }
                Assert.True(File.Exists(Path.Combine(archive, GogArchiveVolume.MarkerName)));
            }
            Assert.NotNull(GogArchiveVolume.Validate(GogArchiveVolume.Confirm(settings)).ArchiveId);
        }
        finally { GogArchiveManifestTests.MountCommand("umount", archive); }
    }

    [Fact]
    public void DefaultIsLocalAndNewCustomDirectoryCanBeExplicitlyConfirmed()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var local = GogArchiveVolume.Validate(new DownloadSettings());
        Assert.Equal(root.GetPath("GogOfflineInstallers"), local.Root);
        Assert.False(Directory.Exists(local.Root));

        var custom = new DownloadSettings { GogArchiveDirectory = "New Offline" };
        Assert.Equal(DownloadReason.ArchiveVolumeUnverified,
            Assert.Throws<GogArchiveVolumeException>(() => GogArchiveVolume.Validate(custom)).Reason);
        Assert.False(Directory.Exists(root.GetPath("New Offline")));
        var confirmed = GogArchiveVolume.Confirm(custom);
        var target = GogArchiveVolume.Validate(confirmed);
        Assert.Equal(root.GetPath("New Offline"), target.Root);
        Assert.Equal("New Offline", confirmed.GogArchiveDirectory);
        Assert.True(File.Exists(Path.Combine(target.Root, GogArchiveVolume.MarkerName)));
    }

    [Fact]
    public void OldArchiveIsPreservedUntilConfirmedAndKnownFolderCanMoveWithPortableRoot()
    {
        using var root = new TemporaryDirectory();
        var original = root.CreateDirectory("Original");
        var moved = root.GetPath("Moved");
        var archive = new DownloadSettings { GogArchiveDirectory = "Offline" };
        DownloadSettings confirmed;
        using (new EnvironmentVariableScope(("APPIMAGE", Path.Combine(original, "Retromind.AppImage"))))
        {
            var existing = root.CreateFile("Original/Offline/release.sh", "existing archive");
            Assert.Equal(DownloadReason.ArchiveVolumeUnverified,
                Assert.Throws<GogArchiveVolumeException>(() => GogArchiveVolume.Validate(archive)).Reason);
            Assert.Equal("existing archive", File.ReadAllText(existing));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(existing)!, GogArchiveVolume.MarkerName)));
            confirmed = GogArchiveVolume.Confirm(archive);
        }

        Directory.Move(original, moved);
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(moved, "Retromind.AppImage")));
        var relocated = GogArchiveVolume.Validate(confirmed);
        Assert.Equal(Path.Combine(moved, "Offline"), relocated.Root);
        Assert.Equal("existing archive", File.ReadAllText(Path.Combine(relocated.Root, "release.sh")));

        var newTarget = GogArchiveVolume.Confirm(confirmed with { GogArchiveDirectory = "Replacement", GogArchiveIdentity = null });
        Assert.NotEqual(confirmed.GogArchiveIdentity, newTarget.GogArchiveIdentity);
        Assert.Equal("Replacement", newTarget.GogArchiveDirectory);
        Assert.Equal("existing archive", File.ReadAllText(Path.Combine(relocated.Root, "release.sh")));
    }

    [Fact]
    public async Task CancellingArchiveCopyKeepsTheStagedPayloadAndReceipt()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var staging = root.CreateDirectory("Staging");
        var source = Path.Combine(staging, "setup.sh");
        const int length = 8 * 1024 * 1024;
        using (var stream = File.Create(source))
            stream.SetLength(length);

        var package = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Fixture", "1",
            [new("https://unused.invalid/", "setup.sh", length)]);
        var receipt = await GogInstallerPayload.CaptureAsync(package, staging, CancellationToken.None);
        receipt.Write(staging);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Archive" });
        var volume = GogArchiveVolume.Validate(settings);
        var destination = Path.Combine(volume.Root, "setup.sh");
        using var stop = new CancellationTokenSource();
        var transfer = GogInstallerArchive.CopyFileAsync(source, destination, stop.Token, verify: temporary =>
        {
            Assert.Equal(length, new FileInfo(temporary).Length);
            stop.Cancel();
            return Task.FromResult(true);
        }, volume: volume);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(stop.IsCancellationRequested);
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(volume.Root, "*.copy"));
        Assert.Equal(receipt.Revision, (await GogInstallerPayload.VerifyAsync(package, staging, receipt.Revision,
            CancellationToken.None))?.Revision);
    }
}

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrivateMount_RetentionStatusFollowsTheCurrentCleanupMedium(bool useTmpfs)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var storage = root.CreateDirectory("storage");
        var replacement = root.CreateDirectory("replacement");
        var portal = root.CreateDirectory("portal");
        using var volatileStorage = useTmpfs ? new MountedFixture(storage, "tmpfs", "none") : null;
        Directory.CreateDirectory(Path.Combine(storage, "Offline"));
        Directory.CreateDirectory(Path.Combine(replacement, "Offline"));
        DownloadSettings original;
        using (new MountedFixture(portal, null, storage))
        {
            var selection = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = Path.Combine(portal, "Offline") });
            Assert.Equal(GogArchiveRetentionStatus.KeepAll, GogArchiveVolume.ReadRetentionStatus(selection));
            original = GogArchiveVolume.Validate(selection).AllowFutureCleanup(selection);
            Assert.Equal(GogArchiveRetentionStatus.CleanupEffective, GogArchiveVolume.ReadRetentionStatus(original));
        }

        var consent = original.ConfirmedGogCleanupConsent;
        Assert.NotNull(consent);
        Assert.Equal(GogArchiveRetentionStatus.VolumeUnavailable, GogArchiveVolume.ReadRetentionStatus(original));
        using (new MountedFixture(portal, null, replacement))
            Assert.Equal(GogArchiveRetentionStatus.ConsentInactive, GogArchiveVolume.ReadRetentionStatus(original));
        using (new MountedFixture(portal, null, storage))
        {
            Assert.Equal(useTmpfs ? GogArchiveRetentionStatus.ConsentInactive : GogArchiveRetentionStatus.CleanupEffective,
                GogArchiveVolume.ReadRetentionStatus(original));
            Assert.Equal(!useTmpfs, GogArchiveVolume.Validate(original).HasCleanupConsent(original));
            Assert.Equal(consent, original.ConfirmedGogCleanupConsent);
            if (useTmpfs)
            {
                var newlyApproved = GogArchiveVolume.Validate(original).AllowFutureCleanup(original);
                Assert.NotEqual(consent, newlyApproved.ConfirmedGogCleanupConsent);
                Assert.Equal(GogArchiveRetentionStatus.CleanupEffective, GogArchiveVolume.ReadRetentionStatus(newlyApproved));
                Assert.Equal(GogArchiveRetentionStatus.ConsentInactive, GogArchiveVolume.ReadRetentionStatus(original));
            }
        }
    }

    [Fact]
    public async Task PrivateMount_QueueRejectsFallbackAndReplacementAndReusesStagingAfterRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;

        using var root = new TemporaryDirectory();
        var data = root.CreateDirectory("portable");
        var original = root.CreateDirectory("original-volume");
        var replacement = root.CreateDirectory("replacement-volume");
        var portal = root.CreateDirectory("archive-mountpoint");
        await File.WriteAllTextAsync(Path.Combine(root.CreateDirectory("archive-mountpoint", "Offline"), "sentinel"), "lower");
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(data, "Retromind.AppImage")));

        using var external = new MountedFixture(original, null, root.CreateDirectory("original-backing"));
        using var wrong = new MountedFixture(replacement, "tmpfs", "none");
        Directory.CreateDirectory(Path.Combine(original, "Offline"));
        Directory.CreateDirectory(Path.Combine(replacement, "Offline"));
        var standalone = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = Path.Combine(original, "Standalone") });
        Assert.NotEqual(LinuxFileSystemHelper.ReadEntryIdentity(data)!.Value.MountId, GogArchiveVolume.Validate(standalone).MountId);

        using var first = new MountedFixture(portal, null, original);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = Path.Combine(portal, "Offline") });
        var mount = GogArchiveVolume.Validate(settings);
        Assert.NotEqual(LinuxFileSystemHelper.ReadEntryIdentity(original)!.Value.MountId, mount.MountId);
        var job = new DownloadJob(Guid.NewGuid(), "fixture", DownloadStore.Gog, DownloadKind.OfflineInstaller, "",
            false, false, false, DownloadState.Queued);
        var work = new DownloadExecution(job, settings, false, _ => { }, () => true);
        var transfers = 0;
        using var client = new HttpClient(new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => TokenResponse(),
            "/products/123" => ProductResponse("https://api.gog.com/first"),
            "/first" => JsonResponse("""{"downlink":"https://cdn.gog.test/setup.sh"}"""),
            "/setup.sh" => DuringInstallerTransfer(),
            _ => throw new InvalidOperationException("Unexpected API fixture request.")
        }));
        HttpResponseMessage DuringInstallerTransfer()
        {
            Assert.Equal(1, ++transfers);
            first.Dispose();
            return BytesResponse("game"u8.ToArray());
        }
        var installer = await CreateAuthenticatedServiceAsync(client);
        var queue = new GogQueuedDownloadService(installer);
        var failed = await queue.DownloadAsync(work, "123", GogInstallPlatform.Linux, null, null, CancellationToken.None);
        Assert.Equal(DownloadState.Failed, failed.State);
        Assert.Equal(DownloadReason.ArchiveVolumeMissing, failed.Reason);
        Assert.True(failed.PayloadReady);
        Assert.NotNull(failed.PayloadRevision);
        Assert.Equal(["sentinel"], Directory.GetFileSystemEntries(Path.Combine(portal, "Offline")).Select(Path.GetFileName));

        var retained = work with { Job = job with { Revision = failed.ResolvedRevision!, PayloadReady = true, PayloadRevision = failed.PayloadRevision } };
        using (new MountedFixture(portal, null, replacement))
        {
            var rejected = await queue.DownloadAsync(retained, "123", GogInstallPlatform.Linux, null, null, CancellationToken.None);
            Assert.Equal(DownloadReason.ArchiveVolumeDifferent, rejected.Reason);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(portal, "Offline")));
        }

        using var remounted = new MountedFixture(portal, null, original);
        var restoredSettings = System.Text.Json.JsonSerializer.Deserialize<DownloadSettings>(
            System.Text.Json.JsonSerializer.Serialize(settings))!;
        var after = await queue.DownloadAsync(retained with { Settings = restoredSettings },
            "123", GogInstallPlatform.Linux, null, null, CancellationToken.None);
        Assert.Equal(DownloadState.Completed, after.State);
        Assert.Equal(failed.PayloadRevision, after.PayloadRevision);
        Assert.Equal(1, transfers);
        var archived = Assert.Single(Directory.GetFiles(Path.Combine(original, "Offline"), "setup.sh", SearchOption.AllDirectories));
        Assert.Equal("game", await File.ReadAllTextAsync(archived));
    }

    private sealed class MountedFixture : IDisposable
    {
        private string? _target;

        internal MountedFixture(string target, string? type, string source)
        {
            if (type == null)
                Run("mount", "--bind", source, target);
            else
                Run("mount", "-t", type, "-o", "size=2g", source, target);
            _target = target;
        }

        public void Dispose()
        {
            if (_target is not { } target)
                return;
            Run("umount", target);
            _target = null;
        }

        private static void Run(string program, params string[] arguments)
        {
            var start = new ProcessStartInfo(program) { RedirectStandardError = true };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var diagnostic = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(5000) && process.ExitCode == 0, diagnostic);
        }
    }
}
