using System.IO.Compression;
using System.Security.Cryptography;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchDestinationTests
{
    private static readonly ItchPackageSelection Selection = new(42, Guid.NewGuid(), new(201, null, "game.zip", 10,
        null, true, false, ItchUploadStatus.Ready), "linux");

    [Fact]
    public void DefaultSuggestsAReadableFreeNameAndPreservesLegacyPlans()
    {
        using var temp = new TemporaryDirectory();
        temp.CreateDirectory("Library");
        var parent = temp.GetPath(ItchDownloadPlan.RelativeRoot);
        var first = ItchDownloadPlan.SuggestInstallPath(parent, "Dwarf Fortress", "379047");
        Assert.Equal(Path.Combine(parent, "Dwarf Fortress"), first);
        Assert.False(Directory.Exists(parent));
        var plan = ItchDownloadPlan.Create(temp.RootPath, Selection, null, first);
        Assert.Equal("Library/itchio/Dwarf Fortress", plan.InstallPath);
        var legacy = ItchDownloadPlan.Create(temp.RootPath, Selection, null);
        Assert.Equal("Library/itchio/game-379047", legacy.GetInstallPath("379047"));
        Assert.Equal(plan.OpenTarget(temp.RootPath), legacy.OpenTarget(temp.RootPath));
        temp.CreateDirectory("Library/itchio/Dwarf Fortress");
        var second = ItchDownloadPlan.SuggestInstallPath(parent, "Dwarf Fortress", "379047", path => path.EndsWith("(2)"));
        Assert.Equal(Path.Combine(parent, "Dwarf Fortress (3)"), second);
    }

    [Fact]
    public async Task ConcurrentJobsReuseTheParentMarkerWithoutReplacingIt()
    {
        using var temp = new TemporaryDirectory();
        var parent = temp.CreateDirectory("selected");
        var paths = Enumerable.Range(1, 8).Select(index => Path.Combine(parent, $"Game {index}"));
        var plans = await Task.WhenAll(paths.Select(path => Task.Run(() => ItchDownloadPlan.Create(temp.RootPath, Selection, null, path))));
        Assert.Single(plans.Select(plan => plan.TargetId).Distinct());
        Assert.All(plans, plan => Assert.Equal(parent, plan.OpenTarget(temp.RootPath).Path));
        Assert.Equal(Path.Combine(parent, ".retromind-target.json"), Assert.Single(Directory.GetFiles(parent)));
    }

    [Fact]
    public async Task ReloadedPortableJobResolvesAgainstTheMovedDataRootAndCanRecoverAnInstall()
    {
        using var temp = new TemporaryDirectory();
        var data = temp.CreateDirectory("original", "Library", "Custom");
        var root = temp.GetPath("original");
        var path = Path.Combine(data, "My Game");
        var plan = ItchDownloadPlan.Create(root, Selection, null, path, preferPortablePath: true) with { ChooseLaunchTarget = true };
        var job = Job(plan);
        var queue = Path.Combine(root, "downloads.json");
        using (var store = new DownloadQueueStore(queue))
        {
            store.Load();
            store.Save([job]);
        }
        var before = new ItchInstallation(root, job);
        var work = await before.OpenWorkAsync(before.Target(), CancellationToken.None);
        File.WriteAllText(Path.Combine(work.Path, "part-fixture"), "keep");
        var moved = temp.GetPath("moved");
        Directory.Move(root, moved);
        using var resumed = new DownloadQueueStore(Path.Combine(moved, "downloads.json"));
        var reloaded = Assert.Single(resumed.Load().Jobs);
        Assert.Equal(plan, reloaded.Itch);
        var after = new ItchInstallation(moved, reloaded);
        Assert.Equal("Library/Custom/My Game", after.StoredPath);
        Assert.Equal(Path.Combine(moved, "Library/Custom"), after.Target().Path);
        Assert.Equal("keep", File.ReadAllText(Path.Combine((await after.OpenWorkAsync(after.Target(), CancellationToken.None)).Path, "part-fixture")));
        Assert.Throws<ItchException>(() => before.Target());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishesOnTheSelectedExternalParent(bool preferPortablePath)
    {
        using var temp = new TemporaryDirectory();
        using var disk = new TemporaryDirectory();
        var target = disk.GetPath("My Game");
        var plan = ItchDownloadPlan.Create(temp.RootPath, Selection, null, target, preferPortablePath);
        Assert.Equal(target, plan.InstallPath);
        var operation = new ItchInstallation(temp.RootPath, Job(plan));
        var root = operation.Target();
        var work = await operation.OpenWorkAsync(root, CancellationToken.None);
        var packagePath = Path.Combine(work.Path, "package");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("run.sh").Open()))
            writer.Write("#!/bin/sh\ntrue\n");
        var bytes = File.ReadAllBytes(packagePath);
        var package = new ItchLocalPackage(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        using var source = operation.OpenPackage(work);
        await source.HashAsync(package, null, CancellationToken.None);
        var candidate = operation.Extract(root, work, source, CancellationToken.None);
        Assert.Equal(temp.GetPath("State", "Downloads", "Itch"), Path.GetDirectoryName(work.Path));
        Assert.Equal(disk.RootPath, Path.GetDirectoryName(candidate.Directory.Path));
        Assert.False(Directory.Exists(target));
        var choice = Assert.Single(ItchLaunchTarget.Find(candidate.Directory, "linux"));
        var receipt = operation.Publish(root, candidate, package, choice);
        Assert.Equal(receipt.Job, operation.Recover(root)?.Job);
        var item = new MediaItem();
        Retromind.ViewModels.DesktopItchWorkflow.ApplyInstallation(item, operation, receipt, null, null);
        var launch = Assert.Single(item.Files);
        Assert.Equal(MediaFileKind.Absolute, launch.Kind);
        Assert.Equal(Path.Combine(target, "run.sh"), launch.Path);
        Assert.Equal(target, item.WorkingDirectory);
        Assert.Equal(target, item.CustomFields[CustomFieldKeyHelper.StoreInstallPath]);
        Assert.False(Directory.Exists(temp.GetPath("Library")));
    }

    [Fact]
    public void ADisconnectedOrReplacedParentCannotRedirectTheJobToAnotherLocation()
    {
        using var temp = new TemporaryDirectory();
        var dataRoot = temp.CreateDirectory("data", "Library", "itchio");
        var parent = temp.CreateDirectory("volume");
        var plan = ItchDownloadPlan.Create(temp.GetPath("data"), Selection, null, Path.Combine(parent, "Game"));
        var disappeared = temp.GetPath("removed-volume");
        Directory.Move(parent, disappeared);
        var operation = new ItchInstallation(temp.GetPath("data"), Job(plan));
        Assert.Equal(ItchFailure.TargetUnavailable, Assert.Throws<ItchException>(() => operation.Target()).Failure);
        Directory.CreateDirectory(parent);
        File.Copy(Path.Combine(disappeared, ".retromind-target.json"), Path.Combine(parent, ".retromind-target.json"));
        Assert.Equal(ItchFailure.TargetUnavailable, Assert.Throws<ItchException>(() => operation.Target()).Failure);
        Assert.Empty(Directory.GetFileSystemEntries(dataRoot));
        Assert.Single(Directory.GetFileSystemEntries(parent));
    }

    [Fact]
    public void OccupiedFoldersAndSymbolicDestinationsAreRejectedWithoutTouchingUserFiles()
    {
        using var temp = new TemporaryDirectory();
        var parent = temp.CreateDirectory("disk");
        var path = Path.Combine(parent, "Game");
        var plan = ItchDownloadPlan.Create(temp.RootPath, Selection, null, path);
        Directory.CreateDirectory(path);
        var save = Path.Combine(path, "save.txt");
        File.WriteAllText(save, "user files");
        Assert.Equal(ItchFailure.TargetOccupied, Assert.Throws<ItchException>(() =>
            ItchDownloadPlan.Create(temp.RootPath, Selection, null, path)).Failure);
        var operation = new ItchInstallation(temp.RootPath, Job(plan));
        Assert.Equal(ItchFailure.TargetOccupied, Assert.Throws<ItchException>(() => operation.Recover(operation.Target())).Failure);
        var link = temp.GetPath("link");
        Directory.CreateSymbolicLink(link, parent);
        Assert.Throws<IOException>(() => ItchDownloadPlan.Create(temp.RootPath, Selection, null, Path.Combine(link, "Other")));
        Assert.Equal("user files", File.ReadAllText(save));
    }

    private static DownloadJob Job(ItchDownloadPlan plan) => new(Guid.NewGuid(), "item", DownloadStore.Itch,
        DownloadKind.Installation, "", false, false, false, DownloadState.Queued, Platform: "linux", StoreGameId: "379047", Itch: plan);
}
