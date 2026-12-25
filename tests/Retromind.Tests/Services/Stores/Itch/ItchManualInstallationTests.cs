using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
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
    [InlineData("linux", false, false)]
    [InlineData("linux", true, false)]
    [InlineData("linux", false, true)]
    [InlineData("linux", true, true)]
    [InlineData("windows", false, false)]
    [InlineData("windows", true, false)]
    [InlineData("windows", false, true)]
    [InlineData("windows", true, true)]
    public async Task F28K06_F28K07_ManualPackageInstallsInEachNativeMode(string platform, bool direct, bool archive)
    {
        using var temp = new TemporaryDirectory();
        var zip = CreateArchive(temp, platform, "local.zip");
        var result = await ExecuteReloadedAsync(temp, zip, platform, direct: direct, archivePackage: archive);
        Assert.Equal(DownloadState.Completed, result.Job.State);
        Assert.Equal(direct, result.Settings.DownloadManagerDisabled);
        Assert.Equal(!archive, result.Settings.GameArchiveDisabled);
        var install = new ItchInstallation(temp.RootPath, result.Job);
        var receipt = Assert.IsType<ItchInstallReceipt>(install.Recover(install.Target()));
        Assert.Equal(platform, receipt.Platform);
        Assert.Equal(archive, receipt.ArchiveGeneration.HasValue);
        var reopened = JsonSerializer.Deserialize<MediaItem>(JsonSerializer.Serialize(result.Item))!;
        Assert.Equal(platform == "windows" ? "test-runner" : null, reopened.RunnerVersionId);
        if (platform == "windows")
        {
            using var portable = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
            Assert.Equal(temp.GetPath("wine"), LaunchExecutablePathHelper.ResolveConfiguredPath(reopened.LauncherPath));
        }
        if (platform == "linux")
        {
            using var started = Process.Start(new ProcessStartInfo(temp.GetPath("selected/Game/run.sh")) { UseShellExecute = false });
            Assert.NotNull(started);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await started.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, started.ExitCode);
        }
    }

    [Theory]
    [InlineData("html", false, false)]
    [InlineData("html", false, true)]
    [InlineData("html", true, false)]
    [InlineData("html", true, true)]
    [InlineData("windows", true, false)]
    public async Task F28J01_ReloadedHtmlInstallPreservesResourcesAndUsesTheVerifiedPage(string platform, bool direct, bool archive)
    {
        using var temp = new TemporaryDirectory();
        var zip = HtmlArchive(temp, "play.zip");
        var result = await ExecuteReloadedAsync(temp, zip, platform, useRunner: false, direct: direct, archivePackage: archive);
        Assert.Equal(DownloadState.Completed, result.Job.State);
        var item = System.Text.Json.JsonSerializer.Deserialize<MediaItem>(System.Text.Json.JsonSerializer.Serialize(result.Item))!;
        var install = new ItchInstallation(temp.RootPath, result.Job);
        var receipt = Assert.IsType<ItchInstallReceipt>(install.Recover(install.Target()));
        Assert.True(receipt.Launch.Browser);
        Assert.Equal("Nested ä/Start # one.HTML", receipt.Launch.Path);
        Assert.Equal("selected/Game/Nested ä/Start # one.HTML", item.GetPrimaryFile()?.Path);
        Assert.Null(item.LauncherPath);
        Assert.Null(item.RunnerVersionId);
        Assert.True(File.Exists(temp.GetPath("selected/Game/Nested ä/js/game.js")));
        Assert.True(File.Exists(temp.GetPath("selected/Game/Nested ä/LICENSE.txt")));
        Assert.Equal(archive, receipt.ArchiveGeneration.HasValue);
        Assert.True(File.Exists(zip));

        var opened = new List<string>();
        Task<bool> Open(string path, CancellationToken _)
        {
            opened.Add(path);
            return Task.FromResult(true);
        }
        var resultLaunch = await ItchBrowserLaunch.OpenAsync(item, temp.RootPath, Open, default);
        Assert.True(resultLaunch.IsStarted);
        Assert.False(resultLaunch.WasSessionTracked);
        var start = temp.GetPath("selected/Game/Nested ä/Start # one.HTML");
        Assert.Equal(start, Assert.Single(opened));
        Assert.False((await ItchBrowserLaunch.OpenAsync(item, temp.RootPath, (_, _) => Task.FromResult(false), default)).IsStarted);
        File.Delete(start);
        Assert.False((await ItchBrowserLaunch.OpenAsync(item, temp.RootPath, Open, default)).IsStarted);
        File.CreateSymbolicLink(start, temp.CreateFile("outside.html", "<html><canvas></canvas></html>"));
        Assert.False((await ItchBrowserLaunch.OpenAsync(item, temp.RootPath, Open, default)).IsStarted);
        Assert.Single(opened);
    }

    [Fact]
    public async Task F28J01_RetryReusesTheUnchangedSourceOfAnOlderFailedWindowsJob()
    {
        using var root = new TemporaryDirectory();
        var zip = HtmlArchive(root, "unchanged.zip");
        var result = await ExecuteReloadedAsync(root, zip, "windows", useRunner: false, retry: true);
        Assert.Equal(DownloadState.Completed, result.Job.State);
        Assert.True(ItchBrowserLaunch.IsExpected(result.Item));
        Assert.Null(result.Item.RunnerVersionId);
    }

    [Fact]
    public async Task F28J01_PrivateMount_ReinstallsFromArchiveAndStartsWithTheArchiveDisconnected()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var medium = root.CreateDirectory("Medium");
        var archive = root.CreateDirectory("Confirmed Archive");
        var zip = HtmlArchive(root, "first.zip");
        MediaItem? item = null;
        Retromind.Tests.Services.Stores.Gog.GogArchiveManifestTests.MountCommand("mount", "--bind", medium, archive);
        try
        {
            var installed = await ExecuteReloadedAsync(root, zip, ItchPlatform.Browser, archivePackage: true);
            Assert.Equal(DownloadState.Completed, installed.Job.State);
            var original = ItchUpdateTarget.Capture(installed.Item)!;
            var path = root.GetPath("selected/Game");
            var uninstall = Assert.IsType<ItchRemovalPlan>(ItchUninstall.Preview(root.RootPath, original, path, []));
            ItchUninstall.Confirm(root.RootPath, uninstall);
            Assert.False(ItchUninstall.Execute(root.RootPath, path, uninstall).Leftovers);
            Assert.False(Directory.Exists(path));
            File.Delete(zip);

            var entry = Assert.Single(new ItchArchiveStore(root.RootPath).ListProduct(installed.Settings, "101"));
            var plan = ItchDownloadPlan.Create(root.RootPath, entry.Selection, null, root.GetPath("selected/Game")) with
            { ArchivedSource = entry.Source };
            var job = installed.Job with { Id = Guid.NewGuid(), State = DownloadState.Queued, Itch = plan };
            var again = await ExecuteReloadedAsync(root, Path.Combine(archive, "itch.io", entry.Receipt.PackagePath),
                ItchPlatform.Browser, prepared: (job, installed.Settings));
            Assert.Equal(DownloadState.Completed, again.Job.State);
            item = again.Item;
        }
        finally { Retromind.Tests.Services.Stores.Gog.GogArchiveManifestTests.MountCommand("umount", archive); }
        Assert.NotNull(item);
        var launch = await ItchBrowserLaunch.OpenAsync(item, root.RootPath, (page, _) =>
        {
            Assert.Equal(root.GetPath("selected/Game/Nested ä/Start # one.HTML"), page);
            return Task.FromResult(true);
        }, default);
        Assert.True(launch.IsStarted);
    }

    [Fact]
    public async Task F28J01_IntactDocumentationPackageReportsTheMissingStartAndKeepsTheSource()
    {
        using var temp = new TemporaryDirectory();
        var zip = temp.GetPath("documentation.zip");
        using (var files = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var file = files.CreateEntry("docs/index.html").Open())
            file.Write("<!doctype html><html><script>void 0</script>Manual</html>"u8);
        var result = await ExecuteReloadedAsync(temp, zip, ItchPlatform.Browser, useRunner: false);
        Assert.Equal(DownloadReason.ItchNoStartTarget, result.Job.Reason);
        Assert.True(File.Exists(zip));
        Assert.False(Directory.Exists(temp.GetPath("selected/Game")));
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

    private static async Task<(DownloadJob Job, MediaItem Item, DownloadSettings Settings)> ExecuteReloadedAsync(TemporaryDirectory temp, string archive,
        string platform, Action? afterQueue = null, bool useRunner = true, bool direct = false, bool archivePackage = false,
        (DownloadJob Job, DownloadSettings Settings)? prepared = null, bool retry = false)
    {
        using var env = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var job = prepared?.Job ?? MakeJob(temp, archive, platform);
        if (retry) job = job with { State = DownloadState.Failed, Reason = DownloadReason.ItchInvalidPackage };
        var settings = new AppSettings { Downloads = prepared?.Settings ?? new DownloadSettings
        {
            GameArchiveDisabled = !archivePackage, DownloadManagerDisabled = direct
        } };
        if (archivePackage)
        {
            settings.Downloads = Retromind.Services.Stores.GameArchiveConfiguration.Confirm(settings.Downloads, "Confirmed Archive", temp.RootPath, true);
            var target = new ItchArchiveStore(temp.RootPath).Current(settings.Downloads);
            job = job with { Itch = job.Itch! with { Archive = new(target, "Test Game", new("play.zip", null, null, null, null), Only: false) } };
        }
        if (!useRunner) job = job with { Itch = job.Itch! with { RunnerId = null } };
        var queue = temp.GetPath("State", "downloads.json");
        using (var state = new DownloadQueueStore(queue))
        {
            state.Load();
            if (!direct) state.Save([job]);
        }
        afterQueue?.Invoke();
        var original = File.Exists(archive) ? File.ReadAllBytes(archive) : null;
        var originalTime = File.GetLastWriteTimeUtc(archive);
        if (platform == "windows" && useRunner)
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
        manager.Start(settings.Downloads, (execution, ct) => workflow.ExecuteInstallAsync(item, execution, ct));
        try
        {
            if (direct) Assert.True(manager.Enqueue(job.ItemId, job.Store, job.Kind, platform: job.Platform,
                storeGameId: job.StoreGameId, itch: job.Itch, requestedId: job.Id));
            if (retry) Assert.True(manager.Change(job.Id, DownloadAction.Retry));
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
            return (result, item, settings.Downloads);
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

    internal static string HtmlArchive(TemporaryDirectory temp, string name, string page = "Nested ä/Start # one.HTML")
    {
        var path = temp.GetPath(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var entry = archive.CreateEntry(page).Open())
            entry.Write("<!doctype html><html><canvas></canvas><script src='js/game.js'></script></html>"u8);
        using (var entry = archive.CreateEntry("Nested ä/js/game.js").Open())
            entry.Write("document.title = 'Synthetic test game';"u8);
        using (var entry = archive.CreateEntry("Nested ä/LICENSE.txt").Open())
            entry.Write("synthetic license fixture"u8);
        return path;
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
