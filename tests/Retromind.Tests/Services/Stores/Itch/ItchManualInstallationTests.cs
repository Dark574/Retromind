using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Security.Cryptography;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchManualInstallationTests
{
    [Theory]
    [InlineData("linux")]
    [InlineData("windows")]
    public async Task ReloadedManualInstallUsesTheOriginalReadOnlyAndPublishesItsOwnReceipt(string platform)
    {
        using var temp = new TemporaryDirectory();
        var archive = CreateArchive(temp, platform, "local-package.data");
        var result = await ExecuteReloadedAsync(temp, archive, platform);

        Assert.Equal(DownloadState.Completed, result.Job.State);
        Assert.True(File.Exists(archive));
        var install = new ItchInstallation(temp.RootPath, result.Job);
        var receipt = Assert.IsType<ItchInstallReceipt>(install.Recover(install.Target()));
        Assert.Equal(ItchPackageOrigin.ManualFile, receipt.PackageOrigin);
        Assert.Equal("101", receipt.Game);
        Assert.Equal(201, receipt.Upload);
        Assert.Equal(301, receipt.Build);
        Assert.Equal(platform, receipt.Platform);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive))), receipt.Sha256);
        Assert.Equal(nameof(ItchPackageOrigin.ManualFile), result.Item.CustomFields[CustomFieldKeyHelper.StoreItchPackageOrigin]);
        Assert.Equal("selected/Game", result.Item.CustomFields[CustomFieldKeyHelper.StoreInstallPath]);
        Assert.True(File.Exists(temp.GetPath("selected/Game", platform == "linux" ? "run.sh" : "Game.exe")));
        Assert.Equal(platform == "linux" ? MediaType.Native : MediaType.Emulator, result.Item.MediaType);
    }

    [Theory]
    [InlineData("missing", (int)DownloadReason.ItchLocalSourceUnavailable)]
    [InlineData("changed", (int)DownloadReason.ItchLocalSourceChanged)]
    [InlineData("invalid-format", (int)DownloadReason.ItchInvalidPackage)]
    [InlineData("truncated-zip", (int)DownloadReason.ItchInvalidPackage)]
    public async Task ReloadedManualInstallRejectsMissingChangedOrDamagedPackages(string scenario, int reason)
    {
        using var temp = new TemporaryDirectory();
        var archive = CreateArchive(temp, "linux", "package.zip");
        if (scenario == "invalid-format")
            File.WriteAllText(archive, "not really a ZIP file");
        if (scenario == "truncated-zip")
            using (var file = File.OpenWrite(archive))
                file.SetLength(file.Length - 10);

        var result = await ExecuteReloadedAsync(temp, archive, "linux", () =>
        {
            if (scenario == "missing")
                File.Delete(archive);
            if (scenario == "changed")
                File.AppendAllText(archive, "modified by the user");
        });
        Assert.Equal(DownloadState.Failed, result.Job.State);
        Assert.Equal((DownloadReason)reason, result.Job.Reason);
        Assert.False(Directory.Exists(temp.GetPath("selected/Game")));
        Assert.Empty(result.Item.Files);
        Assert.Equal(scenario != "missing", File.Exists(archive));
    }

    [Fact]
    public async Task ChangingTheFileDuringHashingOrBeforePublicationAbortsWithoutReplacingTheOriginal()
    {
        using var temp = new TemporaryDirectory();
        var archive = CreateArchive(temp, "linux", "local.zip");
        var job = MakeJob(temp, archive, "linux");
        var install = new ItchInstallation(temp.RootPath, job);
        var target = install.Target();
        var work = await install.OpenWorkAsync(target, CancellationToken.None);
        using (var hashing = install.OpenPackage(work))
        {
            var changed = await Assert.ThrowsAsync<ItchException>(() => hashing.HashAsync(null,
                _ => File.AppendAllText(archive, "change while hashing"), CancellationToken.None));
            Assert.Equal(ItchFailure.LocalSourceChanged, changed.Failure);
        }

        File.Delete(archive);
        CreateArchive(temp, "linux", "local.zip");
        job = job with { Itch = job.Itch! with { LocalSource = ItchLocalPackageSource.Capture(temp.RootPath, archive, true) } };
        install = new ItchInstallation(temp.RootPath, job);
        using var source = install.OpenPackage(work);
        var proof = await source.HashAsync(null, null, CancellationToken.None);
        var candidate = install.Extract(target, work, source, CancellationToken.None);
        var launch = Assert.Single(ItchLaunchTarget.Find(candidate.Directory, "linux"));
        File.AppendAllText(archive, "change before publish");
        var bytes = File.ReadAllBytes(archive);
        Assert.Equal(ItchFailure.LocalSourceChanged,
            Assert.Throws<ItchException>(() => install.Publish(target, candidate, proof, launch, source)).Failure);
        install.DiscardCandidate(target, work);
        new ItchInstallation(temp.RootPath, job with { State = DownloadState.Cancelled }).ReleaseStaging();
        Assert.Equal(bytes, File.ReadAllBytes(archive));
        Assert.False(Directory.Exists(temp.GetPath("selected/Game")));
    }

    private static async Task<(DownloadJob Job, MediaItem Item)> ExecuteReloadedAsync(TemporaryDirectory temp, string archive,
        string platform, Action? afterQueue = null)
    {
        using var env = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var job = MakeJob(temp, archive, platform);
        var queue = temp.GetPath("State", "downloads.json");
        using (var state = new DownloadQueueStore(queue))
        {
            state.Load();
            state.Save([job]);
        }
        afterQueue?.Invoke();
        var original = File.Exists(archive) ? File.ReadAllBytes(archive) : null;
        var originalTime = File.GetLastWriteTimeUtc(archive);
        var settings = new AppSettings();
        if (platform == "windows")
            settings.RunnerVersions.Add(new RunnerVersionConfig { Id = "test-runner", Kind = RunnerVersionKind.Wine,
                Path = temp.CreateFile("wine", "#!/bin/sh\nexit 1\n") });
        var item = new MediaItem { Id = job.ItemId };
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch;
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = job.StoreGameId!;
        var node = new MediaNode("Test") { Items = [item] };
        var workspace = new DesktopStoreWorkspace(settings, GetWindow: () => null, GetStorageProvider: () => null,
            GetRootItems: () => new ObservableCollection<MediaNode> { node }, () => false, () => false, _ => { },
            _ => node, _ => null, () => Task.FromResult(true), () => { }, () => { }, () => { }, _ => Task.CompletedTask,
            (_, _) => Task.CompletedTask);
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(queue, errors, TimeProvider.System, itchDataRoot: temp.RootPath);
        // A missing provider ensures the manual path never attempts a network transfer or a session check.
        var workflow = new DesktopItchWorkflow(workspace, null, null, manager, errors);
        manager.Start(new(), (execution, ct) => workflow.ExecuteInstallAsync(item, execution, ct));
        try
        {
            while (Assert.Single(manager.Snapshot()).Job.State is not (DownloadState.Completed or DownloadState.Failed))
                await Task.Delay(10, timeout.Token);
            var result = Assert.Single(manager.Snapshot()).Job;
            Assert.Equal(job.Itch!.LocalSource, result.Itch!.LocalSource);
            var work = temp.GetPath("State", "Downloads", "Itch", job.Id.ToString("N"));
            Assert.False(File.Exists(Path.Combine(work, "package")));
            if (result.State == DownloadState.Completed)
                while (Directory.Exists(work))
                    await Task.Delay(10, timeout.Token);
            if (original != null)
            {
                Assert.Equal(original, File.ReadAllBytes(archive));
                Assert.Equal(originalTime, File.GetLastWriteTimeUtc(archive));
            }
            return (result, item);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    private static DownloadJob MakeJob(TemporaryDirectory temp, string archive, string platform)
    {
        var target = Path.Combine(temp.CreateDirectory("selected"), "Game");
        var selection = new ItchPackageSelection(42, Guid.NewGuid(), new(201, 301, "package", 0,
            null, true, true, ItchUploadStatus.Ready), platform);
        var plan = ItchDownloadPlan.Create(temp.RootPath, selection, platform == "windows" ? "test-runner" : null, target) with
        {
            LocalSource = ItchLocalPackageSource.Capture(temp.RootPath, archive, preferPortablePath: true)
        };
        return new(Guid.NewGuid(), "game", DownloadStore.Itch, DownloadKind.Installation, "", false, false, false,
            DownloadState.Queued, Platform: platform, StoreGameId: "101", Itch: plan);
    }

    internal static string CreateArchive(TemporaryDirectory temp, string platform, string name)
    {
        var path = temp.GetPath(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var entry = archive.CreateEntry(platform == "linux" ? "run.sh" : "Game.exe").Open();
        if (platform == "linux")
            entry.Write("#!/bin/sh\nexit 0\n"u8);
        else
        {
            var header = new byte[96];
            "MZ"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(60), 64);
            "PE\0\0"u8.CopyTo(header.AsSpan(64));
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(68), 0x8664);
            entry.Write(header);
        }
        return path;
    }
}
