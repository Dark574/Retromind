using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopDownloadTargetTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(true, "123")]
    [InlineData(false, "123")]
    [InlineData(true, "456")]
    [InlineData(false, "456")]
    public void PreparedDlcs_RequireOneOrdinalMatchAcrossTheWholeTree(bool aFirst, string otherProduct)
    {
        using var root = new TemporaryDirectory();
        using var scope = Profile(root);
        var a = Game("A", "123", "501");
        var b = Game("B", otherProduct, "502");
        var parent = new MediaNode("First") { Items = [a] };
        var roots = new ObservableCollection<MediaNode> { parent };
        var second = new MediaNode("Second") { Children = [new MediaNode("Nested") { Items = [b] }] };
        var workflow = new DesktopDownloadWorkflow(Workspace(new(), roots, item => item == a ? parent : second.Children[0]),
            null!, null!, null!, null!, new RecordingErrorService());
        var job = Update(a, DownloadStore.Gog);
        Assert.Equal(["501"], workflow.GetPreparedDlcProducts(job));

        // The workflow visits roots in stack order. Neither order may break a tie.
        roots.Insert(aFirst ? 0 : 1, second);
        Assert.Empty(workflow.GetPreparedDlcProducts(job));
        b.Id = a.Id.ToUpperInvariant();
        Assert.Equal(["501"], workflow.GetPreparedDlcProducts(job));
        roots.Remove(parent);
        Assert.Empty(workflow.GetPreparedDlcProducts(job));
    }

    [Theory]
    [InlineData("gog", true, "123")]
    [InlineData("gog", false, "123")]
    [InlineData("gog", true, "456")]
    [InlineData("gog", false, "456")]
    [InlineData("epic", true, "123")]
    [InlineData("epic", false, "123")]
    [InlineData("epic", true, "456")]
    [InlineData("epic", false, "456")]
    [InlineData("itch", true, "123")]
    [InlineData("itch", false, "456")]
    [InlineData("gog", true, null)]
    public async Task Execution_RechecksCurrentItemsBeforeHandingAGameToTheStore(
        string store, bool aFirst, string? otherProduct)
    {
        using var root = new TemporaryDirectory();
        using var scope = Profile(root);
        var a = Game("A", "123", "501", store);
        var parent = new MediaNode("First") { Items = [a] };
        var roots = new ObservableCollection<MediaNode> { parent };
        var job = store switch
        {
            "gog" => Update(a, DownloadStore.Gog),
            "epic" => Update(a, DownloadStore.Epic),
            _ => ItchJob(root, a)
        };
        var selected = new List<MediaItem>();
        var checking = false;
        var workspace = Workspace(new(), roots, item =>
        {
            if (!checking) return parent;
            // Stop even a regressed implementation before reaching a real provider.
            selected.Add(item);
            return null;
        });

        await RunAsync(root, workspace, job, (workflow, manager) =>
        {
            var dlcs = workflow.GetPreparedDlcProducts(job);
            if (store == "gog") Assert.Equal(["501"], dlcs);
            if (otherProduct == null)
                roots.Clear();
            else
            {
                var b = Game("B", otherProduct, "502", store);
                roots.Insert(aFirst ? 0 : 1, new MediaNode("Second") { Items = [b] });
            }
            checking = true;
            if (store == "itch") manager.ToggleQueuePause();
            else Assert.True(manager.RequestInstallation(job.Id, dlcs));
        }, result =>
        {
            Assert.Equal(DownloadState.Failed, result.State);
            Assert.Equal(DownloadReason.GameUnavailable, result.Reason);
            Assert.Null(result.PendingInstallation);
            Assert.Null(result.RetryAt);
            Assert.Empty(selected);
        });
    }

    [Theory]
    [InlineData("local")]
    [InlineData("gog-local")]
    [InlineData("itch-archive")]
    public async Task OrdersWithTheirOwnTarget_DoNotRequireALibraryMatch(string route)
    {
        using var root = new TemporaryDirectory();
        using var scope = Profile(root);
        var (_, downloads, target) = ItchArchiveStoreTests.Configure(root);
        var job = route switch
        {
            "local" => LocalJob(),
            "gog-local" => LocalGogJob(),
            // The archive branch must reject the wrong volume before any transfer.
            _ => ItchArchiveStoreTests.Order(ItchArchiveStoreTests.Plan(target with { Id = Guid.NewGuid() }))
        };
        var workspace = Workspace(new() { Downloads = downloads }, [], _ => throw new InvalidOperationException());
        var calls = new List<string>();
        Task<DownloadOutcome> Stop(string branch)
        {
            calls.Add(branch);
            return Task.FromResult(new DownloadOutcome(DownloadState.Failed, DownloadReason.LocalSourceUnavailable));
        }
        await RunAsync(root, workspace, job, (workflow, manager) =>
        {
            workflow.ExecuteOfflinePackage = (_, _) => Stop("local");
            workflow.ExecuteLocalArchiveInstall = (_, _) => Stop("gog-local");
            manager.ToggleQueuePause();
        }, result =>
        {
            if (route == "itch-archive")
            {
                Assert.Empty(calls);
                Assert.Equal(DownloadReason.ItchArchiveChanged, result.Reason);
            }
            else Assert.Equal(route, Assert.Single(calls));
        });
    }

    private static async Task RunAsync(TemporaryDirectory root, DesktopStoreWorkspace workspace, DownloadJob job,
        Action<DesktopDownloadWorkflow, DownloadManagerService> request, Action<DownloadJob> verify)
    {
        var path = root.GetPath("State", "downloads.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save([job], isPaused: job.State == DownloadState.Queued);
        }
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(path, errors, TimeProvider.System, itchDataRoot: root.RootPath);
        var services = new ServiceCollection();
        services.AddSingleton(workspace.Settings);
        services.AddSingleton<SettingsService>();
        App.ConfigureServices(services);
        services.AddSingleton(manager);
        services.AddSingleton<IErrorService>(errors);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DesktopStoreWorkflowFactory>();
        var (_, _, workflow) = factory.Create(workspace, factory.CreateItch(workspace));
        var finished = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe()
        {
            var current = manager.Snapshot().SingleOrDefault().Job;
            if (current?.State is DownloadState.Failed or DownloadState.RepairRequired or DownloadState.Completed)
                finished.TrySetResult(current);
        }
        try
        {
            manager.Changed += Observe;
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                workflow.Start();
                request(workflow, manager);
            });
            var result = await finished.Task.WaitAsync(Timeout);
            Assert.Equal(job.Id, result.Id);
            verify(result);
        }
        finally
        {
            manager.Changed -= Observe;
            await UiThreadHelper.InvokeAsync(workflow.StopAsync).WaitAsync(Timeout);
            workflow.Release();
        }
        using var reopened = new DownloadQueueStore(path);
        var state = reopened.Load();
        Assert.Empty(state.PendingGogStaging ?? []);
        var saved = Assert.Single(state.Jobs);
        Assert.Equal((job.Id, job.ItemId, job.StoreGameId, job.Revision, job.PayloadReady),
            (saved.Id, saved.ItemId, saved.StoreGameId, saved.Revision, saved.PayloadReady));
        verify(saved);
    }

    private static EnvironmentVariableScope Profile(TemporaryDirectory root) =>
        new(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));

    private static DesktopStoreWorkspace Workspace(AppSettings settings, ObservableCollection<MediaNode> roots,
        Func<MediaItem, MediaNode?> parent) =>
        new(settings, () => null, () => null, () => roots, () => false, () => false, _ => { }, parent,
            _ => null, () => Task.FromResult(true), () => { }, () => { }, () => { },
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask);

    private static MediaItem Game(string name, string product, string dlc, string provider = "gog") =>
        new(name)
        {
            Id = "game-id",
            CustomFields =
            {
                [CustomFieldKeyHelper.StoreProviderId] = provider,
                [CustomFieldKeyHelper.StoreGameId] = product
            },
            GogDlcInstallations = [new GogDlcInstallationState { ProductId = dlc, Title = dlc, Platform = "linux" }]
        };

    private static DownloadJob Update(MediaItem item, DownloadStore store) =>
        new(Guid.NewGuid(), item.Id, store, DownloadKind.Update, new string('A', 64), false, false, false,
            DownloadState.InstallationPending, PayloadReady: store == DownloadStore.Gog, StoreGameId: "123");

    private static DownloadJob ItchJob(TemporaryDirectory root, MediaItem item)
    {
        var source = ItchManualInstallationTests.CreateArchive(root, "linux", "package.zip");
        var selection = DesktopItchWorkflow.ManualPackageChoices().Single(choice => choice.Value.Platform == "linux").Value;
        var plan = ItchDownloadPlan.Create(root.RootPath, selection, null, root.GetPath("game")) with
        {
            LocalSource = ItchLocalPackageSource.Capture(root.RootPath, source, true)
        };
        return new(Guid.NewGuid(), item.Id, DownloadStore.Itch, DownloadKind.Installation, "", false, false,
            false, DownloadState.Queued, Platform: "linux", StoreGameId: "123", Itch: plan);
    }

    private static DownloadJob LocalJob()
    {
        var digest = new string('A', 64);
        var source = new LocalArchivePackageRef(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), digest);
        var plan = new LocalArchiveInstallPlan(1, source, "Game", "1.0", "games", "Library/Game", "Library",
            digest, false, null, null, null, null, digest, null, null, null);
        return new(Guid.NewGuid(), "entry", DownloadStore.Local, DownloadKind.Installation, digest,
            false, true, true, DownloadState.Queued, PayloadReady: true, Platform: "linux", LocalArchive: plan);
    }

    private static DownloadJob LocalGogJob()
    {
        var id = Guid.NewGuid().ToString("N");
        var hash = StoreInstallationReceipt.Hash("123");
        var receipt = new GogArchivePackageReceipt(4, id, hash, new("123", "Game", "Game", null), "Game",
            GogInstallPlatform.Linux, "en", "123", "1.0", hash, hash,
            [new("game.sh", 12000, hash, null, null, default(LinuxFileSystemHelper.FileStamp))],
            GogArchiveReceiptEvidence.Provider, DateTimeOffset.UtcNow);
        var main = GogArchiveManifestStore.CaptureLocalArchiveComponent(receipt, "Game", "1.0");
        var local = new GogArchiveInstallTarget("category", "Library/Game", false, "Library", hash, false, hash);
        return new(Guid.NewGuid(), "entry", DownloadStore.Gog, DownloadKind.Installation, main.Revision, false, true,
            true, DownloadState.Queued, PayloadReady: true, Platform: main.Platform, StoreGameId: main.Product,
            PayloadRevision: main.Payload, ArchiveTarget: new("Offline", $"v1:{id}:-1"),
            GogPlan: new(2, main, [], hash, StoreInstallationReceipt.Hash(local.Path), Clean: false, Local: local));
    }
}
