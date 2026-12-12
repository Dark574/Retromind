using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveIntegrityTests
{
    [Fact]
    public async Task OfflineCheckIncludesHistoricalGenerationsAndReportsEachFileCondition()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22"], ["11"]);
        api.AddProduct("11", "Game", ["22"], api.Group("windows", "en", "1", "1", api.Part("setup.exe", "game"),
            api.Part("setup-1.bin", "good"), api.Part("setup-2.bin", "abcd"), api.Part("setup-3.bin", "data"),
            api.Part("setup-4.bin", "hide")));
        api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "dlc", "2", api.Part("dlc.sh", "dlc")));
        var game = root.CreateFile("archive/Game/setup.exe", "game");
        var changed = root.CreateFile("archive/Game/setup-1.bin", "good");
        var damaged = root.CreateFile("archive/Game/setup-2.bin", "abcd");
        var missing = root.CreateFile("archive/Game/setup-3.bin", "data");
        var unsafeFile = root.CreateFile("archive/Game/setup-4.bin", "hide");
        var outside = root.CreateFile("setup-4.bin", "hide");
        var dlc = root.CreateFile("archive/Game/dlc.sh", "dlc");
        var historical = root.CreateFile("archive/Game/Old/setup_old.sh", "older");
        var legacy = new GogInstallerPayload(1, new string('A', 64),
            [new("setup_old.sh", 5, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("older"))))]);
        root.CreateFile($"archive/Game/Old/.retromind-gog-11-linux-{legacy.PackageRevision}", "");
        root.CreateFile($"archive/Game/Old/.retromind-gog-payload-v1-{legacy.PackageRevision}.json", JsonSerializer.Serialize(legacy));
        var setup = await Prepare(root, api, new("11", "Game", "Game"), new("22", "Expansion", "Game", "11"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var old = Assert.Single((await api.Inventory.ScanAsync(setup.Settings)).Directories.SelectMany(dir => dir.Packages),
            package => package.Evidence == GogArchiveEvidence.Historical);
        var receipt = Saved(await Adopt(api, setup, new("Game/Old", old)));
        Assert.Equal(GogArchiveManagement.HistoricalRestricted, receipt.Management);
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(damaged, "dcba");
        File.Delete(missing);
        File.Delete(unsafeFile);
        File.CreateSymbolicLink(unsafeFile, outside);

        await api.Auth.SignOutAsync(forgetPersistentToken: true);
        var requests = api.RequestPaths.Count;
        var evidence = ReceiptPaths(root).Append(root.GetPath("archive", GogArchiveManifest.FileName))
            .ToDictionary(path => path, File.ReadAllBytes);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => throw new InvalidOperationException("The check must not open a dialog."));
        Assert.False(model.CheckIntegrity.CanExecute(null));
        using (var monitor = new GogArchiveManifestTests.OpenMonitor([game, dlc]))
        {
            await model.LoadAssignments.ExecuteAsync(null);
            Assert.True(model.CheckIntegrity.CanExecute(null));
            Assert.Null(model.HeaderIntegrity);
            Assert.False(monitor.HasActivity());
        }
        using (var monitor = new GogArchiveManifestTests.OpenMonitor([dlc, outside]))
        {
            var selected = await setup.Store.CheckIntegrityAsync(setup.Settings, new HashSet<string> { "11" }, null, default);
            Assert.DoesNotContain(selected.Files, file => file.Product == "Expansion");
            Assert.False(monitor.HasActivity());
        }
        var result = await setup.Store.CheckIntegrityAsync(setup.Settings, new HashSet<string>(), null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Incomplete, result.Status);
        Assert.Equal(new GogArchiveIntegrityProgress(7, 7, 20), result.Progress);
        Assert.Equal(GogArchiveIntegrityFinding.Match, Finding(game));
        Assert.Equal(GogArchiveIntegrityFinding.Changed, Finding(changed));
        Assert.Equal(GogArchiveIntegrityFinding.Damaged, Finding(damaged));
        Assert.Equal(GogArchiveIntegrityFinding.Missing, Finding(missing));
        Assert.Equal(GogArchiveIntegrityFinding.Unreadable, Finding(unsafeFile));
        Assert.Equal(GogArchiveIntegrityFinding.Match, Finding(dlc));
        Assert.Equal(GogArchiveIntegrityFinding.Match, Finding(historical));
        Assert.Contains(result.Files, file => file.Generation == receipt.GenerationId);

        await model.CheckIntegrity.ExecuteAsync(null);
        var archiveReport = Assert.IsType<GogArchiveInventoryViewModel.IntegrityPanel>(model.HeaderIntegrity);
        Assert.Equal(4, archiveReport.Issues.Count);
        Assert.True(model.CanDismissArchiveIntegrity);
        model.DismissArchiveIntegrity.Execute(null);
        Assert.Null(model.HeaderIntegrity);

        Assert.Equal(requests, api.RequestPaths.Count);
        foreach (var (path, data) in evidence)
            Assert.Equal(data, File.ReadAllBytes(path));
        Assert.Equal("hide", File.ReadAllText(outside));

        GogArchiveIntegrityFinding Finding(string path) => Assert.Single(result.Files,
            file => file.RelativePath == Path.GetRelativePath(root.GetPath("archive"), path)).Finding;
    }

    [Fact]
    public async Task StartingTheArchiveCheckDisablesBothStartCommandsAndAllowsCancellationFromItsPanel()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        var payload = root.CreateFile("archive/Game/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        Saved(await Adopt(api, setup));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => throw new InvalidOperationException("The check must not open a dialog."));
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.True(model.CheckIntegrity.CanExecute(null));
        Assert.True(model.CheckInstallerIntegrity.CanExecute(null));
        GogArchiveInventoryViewModel.IntegrityPanel? started = null;
        model.PropertyChanged += CancelFromPanel;
        using (var monitor = new GogArchiveManifestTests.OpenMonitor([payload]))
        {
            await model.CheckIntegrity.ExecuteAsync(null);
            Assert.False(monitor.HasActivity());
        }
        model.PropertyChanged -= CancelFromPanel;
        Assert.NotNull(started);
        Assert.Same(started, model.HeaderIntegrity);
        Assert.False(started.IsRunning);
        Assert.Equal(GogArchiveStrings.Get("Integrity.Status.Cancelled", "Cancelled"), started.Result);
        Assert.True(model.CheckIntegrity.CanExecute(null));
        Assert.True(model.CheckInstallerIntegrity.CanExecute(null));

        await model.CheckIntegrity.ExecuteAsync(null);
        Assert.NotSame(started, model.HeaderIntegrity);
        Assert.Equal(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"), model.HeaderIntegrity!.Result);
        Assert.Equal("original", File.ReadAllText(payload));

        void CancelFromPanel(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(model.HeaderIntegrity) || model.HeaderIntegrity is not { IsRunning: true } panel)
                return;
            started = panel;
            Assert.False(model.CheckIntegrity.CanExecute(null));
            Assert.False(model.CheckInstallerIntegrity.CanExecute(null));
            Assert.False(model.CanDismissArchiveIntegrity);
            Assert.NotEmpty(panel.Progress);
            panel.Cancel.Execute(null);
        }
    }

    [Fact]
    public async Task InstallerCheckReadsOnlyTheSelectedGenerationAndKeepsItsResultWithThatGeneration()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var oldMain = root.CreateFile("archive/Game/setup_old.exe", "game");
        var oldData = root.CreateFile("archive/Game/setup_old-1.bin", "data");
        var newMain = root.CreateFile("archive/Game/setup_new.exe", "newer");
        api.AddProduct("11", "Game", [],
            api.Group("windows", "en", "old", "1", api.Part("setup_old.exe", "game"), api.Part("setup_old-1.bin", "data")),
            api.Group("windows", "en", "new", "1", api.Part("setup_new.exe", "newer")));
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        File.WriteAllText(oldData, "fail");
        var requests = api.RequestPaths.Count;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => throw new InvalidOperationException("The check must not open a dialog."));
        Assert.False(model.CheckInstallerIntegrity.CanExecute(null));
        await model.LoadAssignments.ExecuteAsync(null);
        var generations = model.SelectedOverviewVariant!.Generations;
        var old = Assert.Single(generations, generation => generation.Files.Count == 2);
        var newer = Assert.Single(generations, generation => generation.Files.Count == 1);
        Assert.Equal(old.Version, newer.Version);
        model.SelectedOverviewGeneration = null;
        Assert.False(model.CheckInstallerIntegrity.CanExecute(null));
        model.SelectedOverviewGeneration = old;
        Assert.True(model.CheckInstallerIntegrity.CanExecute(null));

        using (var other = new GogArchiveManifestTests.OpenMonitor([newMain]))
        {
            await model.CheckInstallerIntegrity.ExecuteAsync(null);
            Assert.False(other.HasActivity());
        }

        var report = Assert.IsType<GogArchiveInventoryViewModel.IntegrityPanel>(model.InstallerIntegrity);
        Assert.Equal("Game/setup_old-1.bin", Assert.Single(report.Issues).Path);
        Assert.Equal(GogArchiveStrings.Get("Integrity.File.Damaged", "Size or SHA-256 differs"), Assert.Single(report.Issues).Status);
        Assert.StartsWith("2", report.Progress);
        Assert.Null(model.HeaderIntegrity);
        model.SelectedOverviewGeneration = newer;
        Assert.Null(model.InstallerIntegrity);

        using (var other = new GogArchiveManifestTests.OpenMonitor([oldMain, oldData]))
        {
            await model.CheckInstallerIntegrity.ExecuteAsync(null);
            Assert.False(other.HasActivity());
        }

        Assert.Empty(model.InstallerIntegrity!.Issues);
        Assert.Equal(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"), model.InstallerIntegrity.Result);
        model.SelectedOverviewGeneration = old;
        Assert.Same(report, model.InstallerIntegrity);
        Assert.Equal(requests, api.RequestPaths.Count);
    }

    [Fact]
    public async Task RemovedSelectedReceiptStopsBeforeReadingPayload()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        var payload = root.CreateFile("archive/Game/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var receipt = Saved(await Adopt(api, setup));
        File.Delete(Assert.Single(ReceiptPaths(root)));
        using var monitor = new GogArchiveManifestTests.OpenMonitor([payload]);

        var result = await setup.Store.CheckGenerationIntegrityAsync(setup.Settings, receipt, null, default);

        Assert.Equal(GogArchiveIntegrityStatus.Changed, result.Status);
        Assert.Empty(result.Files);
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task SharedFileIsHashedOnceAndCancellationReturnsOnlyCompletedPaths()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", "same")));
        root.CreateFile("archive/Game/setup.sh", "same");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var current = Saved(await Adopt(api, setup));
        // A historical receipt can still document a file also covered by a later provider receipt.
        var historical = current with
        {
            Evidence = GogArchiveReceiptEvidence.Historical, Management = GogArchiveManagement.HistoricalRestricted,
            Language = null, GroupId = null, VersionLabel = null, Files = [current.Files[0] with { ProviderMd5 = null }]
        };
        historical = historical with { GenerationId = historical.ComputeGenerationId() };
        root.CreateFile("archive/Game/" + historical.FileName,
            JsonSerializer.Serialize(historical, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var ids = new HashSet<string>();
        var result = await setup.Store.CheckIntegrityAsync(setup.Settings, ids, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, result.Status);
        Assert.Equal(2, result.Files.Count);
        Assert.All(result.Files, row => Assert.Equal(GogArchiveIntegrityFinding.Match, row.Finding));
        Assert.Equal(new GogArchiveIntegrityProgress(1, 1, 4), result.Progress);

        using var stop = new CancellationTokenSource();
        var cancelled = await setup.Store.CheckIntegrityAsync(setup.Settings, ids, new CancelAtStart(stop), stop.Token);
        Assert.Equal(GogArchiveIntegrityStatus.Cancelled, cancelled.Status);
        Assert.Empty(cancelled.Files);
        Assert.Equal(0, cancelled.Progress.BytesRead);
    }

    [Fact]
    public async Task PrivateMount_OfflineIntegrityRejectsFallbackAndAcceptsTheOriginalArchiveAgain()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        var backing = root.CreateDirectory("backing");
        var target = root.CreateDirectory("archive");
        root.CreateFile("backing/Game/setup.sh", "original");
        var fallback = root.CreateFile("archive/Game/setup.sh", "original");
        var ids = new HashSet<string>();
        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, target);
        Context setup;
        try
        {
            setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
            Saved(await Adopt(api, setup));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", target); }

        using var monitor = new GogArchiveManifestTests.OpenMonitor([fallback]);
        var unavailable = await setup.Store.CheckIntegrityAsync(setup.Settings, ids, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Unavailable, unavailable.Status);
        Assert.Empty(unavailable.Files);
        Assert.False(monitor.HasActivity());

        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, target);
        try
        {
            var available = await setup.Store.CheckIntegrityAsync(setup.Settings, ids, null, default);
            Assert.Equal(GogArchiveIntegrityStatus.Complete, available.Status);
            Assert.Equal(GogArchiveIntegrityFinding.Match, Assert.Single(available.Files).Finding);
        }
        finally { GogArchiveManifestTests.MountCommand("umount", target); }
    }

    private sealed class CancelAtStart(CancellationTokenSource stop) : IProgress<GogArchiveIntegrityProgress>
    {
        public void Report(GogArchiveIntegrityProgress value) => stop.Cancel();
    }
}
