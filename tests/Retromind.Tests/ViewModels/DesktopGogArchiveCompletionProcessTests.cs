using Retromind.Tests.Services.Stores.Gog;
using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    [Theory]
    [InlineData("before-dlc-save", false, false, false)]
    [InlineData("after-dlc-save", false, true, false)]
    [InlineData("after-second-dlc-save", false, true, true)]
    [InlineData("before-queue-sync", false, true, true)]
    [InlineData("after-queue-sync", false, true, true)]
    [InlineData("after-base-save", true, false, false)]
    public async Task DesktopCompletionSurvivesProcessExitAtPersistenceBoundary(string boundary, bool direct,
        bool firstDlcSaved, bool secondDlcSaved)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new RealRtcwResponses(false);
        using var http = new HttpClient(transport);
        var (settings, _, originals) = await SeedRealRtcwArchiveAsync(root, http, "success", direct);
        root.CreateFile("completion-settings.json", JsonSerializer.Serialize(settings));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(DesktopGogQueuedInstallationTests).Assembly.Location);
        start.ArgumentList.Add("--gog-archive-desktop-completion-probe");
        start.ArgumentList.Add(root.RootPath);
        start.ArgumentList.Add(boundary);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            string? line;
            do { line = await process.StandardOutput.ReadLineAsync().WaitAsync(Timeout); }
            while (line != null && line != "completion-checkpoint");
            Assert.True(line != null, line ?? await errors);
            Assert.All(originals.Values, path => Assert.True(File.Exists(path)));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().WaitAsync(Timeout);
        }

        using var restartedTransport = new RealRtcwResponses(false);
        using var restartedHttp = new HttpClient(restartedTransport);
        DownloadQueueStore.QueueState replay;
        await using (var desktop = await DesktopSession.StartAsync(root, settings, restartedHttp, accept: false))
        {
            var states = desktop.Item.GogDlcInstallations!;
            Assert.Equal(firstDlcSaved, states.Single(state => state.ProductId == CursedSands).InstalledVersion == "2.0");
            Assert.Equal(secondDlcSaved, states.Single(state => state.ProductId == GermanVoicePack).InstalledVersion == "2.0");
            Assert.Equal("2.0", desktop.Item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
            if (!direct)
            {
                Assert.Equal(secondDlcSaved ? DownloadState.Completed : DownloadState.RepairRequired, desktop.CurrentJob.State);
                Assert.Equal(secondDlcSaved ? DownloadReason.None : firstDlcSaved ? DownloadReason.GogInstallationPartial :
                    DownloadReason.SavePending, desktop.CurrentJob.Reason);
                Assert.True(secondDlcSaved ? desktop.RemoveFromHistory(desktop.CurrentJob.Id) : desktop.DiscardRemaining(desktop.CurrentJob.Id));
            }
            if (boundary == "before-dlc-save")
            {
                var stopped = ReadStoredJob(root);
                Assert.True(stopped.GogPlan!.StopAfterCurrent);
                Assert.True(stopped.KeepsPreparedGogSources);
                Assert.Empty(JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(QueuePath(root)))!
                    .PendingArchiveInstalls ?? []);
                Assert.All(originals.Values, path => Assert.True(File.Exists(path)));
                Assert.True(desktop.DecideRecovery(GogInstallDecision.Save));
                using var saving = new CancellationTokenSource(Timeout);
                while (desktop.CurrentJob is not { State: DownloadState.Cancelled, HasUnconfirmedGogInstallation: false })
                    await Task.Delay(20, saving.Token);
                var persisted = Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items);
                Assert.Equal("2.0", persisted.GogDlcInstallations!.Single(dlc => dlc.ProductId == CursedSands).InstalledVersion);
                Assert.Equal("1.0", persisted.GogDlcInstallations!.Single(dlc => dlc.ProductId == GermanVoicePack).InstalledVersion);
                Assert.Empty(JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(QueuePath(root)))!
                    .PendingArchiveInstalls ?? []);
            }
            replay = JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(QueuePath(root)))!;
            desktop.ResumeQueue();
            Assert.All(originals.Values, path => Assert.True(File.Exists(path)));
        }
        Assert.Empty(restartedTransport.Downloads);
        var store = new GogArchiveManifestStore();
        var overview = await store.LoadOverviewAsync(settings.Downloads);
        foreach (var receipt in overview.Receipts)
        {
            Assert.All(receipt.Files, file => Assert.True(File.Exists(root.GetPath("Offline", receipt.SourceDirectory, file.RelativePath))));
            Assert.Null(receipt.InstallCleanup);
            Assert.Null(receipt.OriginalPublication);
            Assert.False(HasCompletedOriginalRemoval(overview, receipt, originals[receipt.Assignment.ProductId]));
        }
        using (var queue = new DownloadQueueStore(QueuePath(root)))
        {
            var saved = queue.Load();
            Assert.Empty(saved.PendingArchiveJobs!);
            Assert.Empty(saved.PendingArchiveInstalls!);
        }
        var beforeReplay = overview.Receipts.Select(receipt => JsonSerializer.Serialize(receipt)).ToArray();
        var repeated = await store.RunCompletionCleanupAsync(settings.Downloads, replay.PendingArchiveJobs!,
            replay.PendingArchiveInstalls!, () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, repeated.Status);
        Assert.Equal(replay.PendingArchiveJobs!.Count, repeated.Jobs.Count);
        Assert.Equal(replay.PendingArchiveInstalls!.Count, repeated.Installations.Count);
        Assert.Equal(beforeReplay, (await store.LoadOverviewAsync(settings.Downloads)).Receipts.Select(receipt => JsonSerializer.Serialize(receipt)));
    }

    [Fact]
    public async Task DesktopCompletionsWaitForTheLeaseAndRespectARevocationAfterInstallation()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new RealRtcwResponses(false);
        using var http = new HttpClient(transport);
        var (settings, job, originals) = await SeedRealRtcwArchiveAsync(root, http, "success");
        var store = new GogArchiveManifestStore();
        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: true, clock: TimeProvider.System);
        var finished = await desktop.RequestAsync(job, repair: false, viaDownloadManager: true);
        Assert.Equal(DownloadState.Completed, finished.State);
        var revoked = (await store.ReadOriginalsAsync(settings.Downloads)).Single(set => set.Key.ProductId == GermanVoicePack);
        await store.RevokeOriginalAsync(settings.Downloads, revoked);
        using (var lease = File.Open(root.GetPath("Offline", GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.True(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease));
            desktop.ResumeQueue();
            await Task.Delay(TimeSpan.FromSeconds(6));
            Assert.All(originals.Values, path => Assert.True(File.Exists(path)));
        }
        var overview = await store.LoadOverviewAsync(settings.Downloads);
        Assert.All(overview.Receipts, receipt => Assert.Null(receipt.InstallCleanup));
        Assert.All(originals.Values, path => Assert.True(File.Exists(path)));
        Assert.Equal(GogOriginalDecisionKind.Revoked, (await store.ReadOriginalsAsync(settings.Downloads))
            .Single(set => set.Key.ProductId == GermanVoicePack).Decision?.Kind);
    }

    private static bool HasCompletedOriginalRemoval(GogArchiveOverview overview, GogArchivePackageReceipt receipt, string original)
    {
        if (receipt.OriginalPublications().Any(publication => publication.Originals.Any(link =>
            link.Progress is { Workspace: null } progress && progress.Steps.Length == link.FileCount &&
            progress.Steps.All(step => step.State == GogArchiveCleanupStepState.Removed)))) return true;
        if (overview.Manifest.Root is not { } root) return false;
        var path = Path.Combine(root, GogArchiveManifestStore.OriginalsFile);
        if (!File.Exists(path)) return false;
        var doc = JsonSerializer.Deserialize<GogOriginalDocument>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return doc?.Entries.Any(decision => decision.Kind == GogOriginalDecisionKind.Consumed &&
            decision.Key.ProductId == receipt.Assignment.ProductId &&
            Path.Combine(root, decision.Key.Installer.Directory, decision.Key.Installer.FileName) == original &&
            decision.CompletedFiles.Contains(decision.Key.Installer.FileName)) == true;
    }

    internal static async Task<int> RunDesktopArchiveCompletionProbeAsync(string[] args)
    {
        using var root = new TemporaryDirectory(args[1]);
        var boundary = args[2];
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(root.GetPath("completion-settings.json")))!;
        using var transport = new RealRtcwResponses(false);
        using var http = new HttpClient(transport);
        AvaloniaTestDispatcher.EnsureStarted();
        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: true,
            beforeLibrarySave: number =>
            {
                if (boundary == "before-dlc-save" && number == 2) Checkpoint();
            },
            libraryPublished: number =>
            {
                if (boundary == "after-base-save" && number == 1 || boundary == "after-dlc-save" && number == 2 ||
                    boundary == "after-second-dlc-save" && number == 3)
                    Checkpoint();
            },
            queueCheckpoint: phase =>
            {
                if ((boundary == "before-queue-sync" && phase == DownloadQueueCheckpoint.BeforeDirectorySync ||
                    boundary == "after-queue-sync" && phase == DownloadQueueCheckpoint.Synced) &&
                    ReadStoredJob(root).State == DownloadState.Completed)
                    Checkpoint();
            });
        if (boundary == "after-base-save")
        {
            var result = await desktop.InstallDirectlyAsync();
            Console.Error.WriteLine($"Install ended at {result.Phase}. {string.Join(" ", desktop.UnexpectedWindows)}");
            Console.Error.WriteLine(desktop.LastProcessLog?.LogText);
        }
        else
            await desktop.RequestAsync(desktop.CurrentJob, repair: false, viaDownloadManager: true);
        return 2;

        static void Checkpoint()
        {
            Console.WriteLine("completion-checkpoint");
            Console.Out.Flush();
            Console.In.ReadLine();
            throw new InvalidOperationException("The process must be stopped at the checkpoint.");
        }
    }
}
