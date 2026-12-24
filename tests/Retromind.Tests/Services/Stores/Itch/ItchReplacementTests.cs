using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchReplacementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28J01_UpdatesKeepThePageOrChooseAgainBeforePublishing(bool keepPath)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        const string page = "Nested/First page.html";
        const string moved = "New folder/index.HTML";
        const string html = "<!doctype html><html><canvas></canvas><script>void 0</script></html>";
        var target = Path.Combine(root.CreateDirectory("games"), "Game");
        var selection = Selection(null) with { Platform = ItchPlatform.Browser };
        var plan = ItchDownloadPlan.Create(root.RootPath, selection, null, target) with
        {
            LocalSource = ItchLocalPackageSource.Capture(root.RootPath, CreateArchive(root, "first", new() { [page] = html }), true)
        };
        var initial = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Itch, DownloadKind.Installation, "", false, false, false,
            DownloadState.Queued, Platform: ItchPlatform.Browser, StoreGameId: "101", Itch: plan);
        var installer = new ItchInstallation(root.RootPath, initial);
        var installTarget = installer.Target();
        var work = await installer.OpenWorkAsync(installTarget, default);
        using var source = installer.OpenPackage(work);
        var artifact = await source.HashAsync(null, null, default);
        var candidate = installer.Extract(installTarget, work, source, default);
        var launch = Assert.Single(ItchLaunchTarget.Find(candidate.Directory, ItchPlatform.Browser));
        var installed = installer.Publish(installTarget, candidate, artifact, launch, source);
        var item = new MediaItem { Id = initial.ItemId };
        var update = PlanReplacement(root, installed, null, "updated", new() { [keepPath ? page : moved] = html })
            with { Platform = ItchPlatform.Browser };
        var replacement = new ItchInstallation(root.RootPath, update);
        var bound = replacement.Target();
        var (old, receipt) = replacement.OpenPrevious(bound);
        var updateWork = await replacement.OpenWorkAsync(bound, default);
        using var input = replacement.OpenPackage(updateWork);
        var downloaded = await input.HashAsync(null, null, default);
        var unpacked = replacement.Extract(bound, updateWork, input, default);
        var tree = new ItchReplacementTree(old, receipt, unpacked, default);
        tree.Merge(ItchConflictResolution.KeepExisting, default);
        var retained = DesktopItchWorkflow.ValidateReplacementLaunch(item, old, unpacked, receipt);
        Assert.Equal(keepPath ? page : null, retained?.Path);
        Assert.True(File.Exists(Path.Combine(target, page)));
        var chosen = retained ?? Assert.Single(ItchLaunchTarget.Find(unpacked.Directory, ItchPlatform.Browser));
        var published = replacement.PublishReplacement(bound, updateWork, unpacked, tree, downloaded, chosen, input);
        Assert.True(published.Launch.Browser);
        Assert.Equal(keepPath ? page : moved, published.Launch.Path);
        Assert.Equal(keepPath, File.Exists(Path.Combine(target, page)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReplacesVerifiedOriginalsWithoutLosingUserFilesAndRecoversAfterExchange(bool wharf, bool usePackage)
    {
        using var root = new TemporaryDirectory();
        var first = await InitialInstall(root, wharf ? 30L : null);
        var game = root.GetPath("games/Game");
        var save = root.CreateFile("games/Game/saves/game.dat", "progress");
        var mod = root.CreateFile("games/Game/mods/custom.pak", "mod");
        var linkedSave = root.CreateFile("games/saved-elsewhere.dat", "linked progress");
        var link = Path.Combine(game, "saved-elsewhere.dat");
        File.CreateSymbolicLink(link, "../saved-elsewhere.dat");
        File.WriteAllText(Path.Combine(game, "settings.ini"), "my-settings");
        File.WriteAllText(Path.Combine(game, "modified-obsolete.txt"), "notes");
        var plan = PlanReplacement(root, first, wharf ? 32L : null, "new", new()
        {
            ["game.sh"] = "#!/bin/sh\necho updated\n",
            ["settings.ini"] = "new-settings",
            ["new.txt"] = "new"
        });
        var install = new ItchInstallation(root.RootPath, plan);
        var target = install.Target();
        var (old, installedReceipt) = install.OpenPrevious(target);
        var originals = ItchOriginalFiles.Read(old, installedReceipt);
        Assert.Equal(ItchOriginalFiles.Version, installedReceipt.Version);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("#!/bin/sh\necho old\n"u8)), originals["game.sh"].Sha256);
        Assert.True(originals["game.sh"].Mode.HasFlag(UnixFileMode.UserExecute));
        var work = await install.OpenWorkAsync(target, default);
        using var source = install.OpenPackage(work);
        var package = await source.HashAsync(null, null, default);
        var candidate = install.Extract(target, work, source, default);
        var prepared = new ItchReplacementTree(old, installedReceipt, candidate, default);
        var conflict = Assert.Single(prepared.Conflicts);
        Assert.Equal("settings.ini", Assert.Single(conflict.Existing));
        prepared.Merge(usePackage ? ItchConflictResolution.UsePackage : ItchConflictResolution.KeepExisting, default);
        Assert.Contains("echo old", File.ReadAllText(Path.Combine(game, "game.sh")));
        Assert.Equal("my-settings", File.ReadAllText(Path.Combine(game, "settings.ini")));
        var receipt = install.PublishReplacement(target, work, candidate, prepared, package, installedReceipt.Launch, source);
        install.DiscardCandidate(target, work);

        // The on-disk exchange has completed while the library still refers to the previous job.
        Assert.True(Directory.Exists(candidate.Directory.Path));
        Assert.Equal("old", File.ReadAllText(Path.Combine(candidate.Directory.Path, "obsolete.txt")));
        var resumed = new ItchInstallation(root.RootPath, plan with { ItchCommitStarted = true });
        var recovered = Assert.IsType<ItchInstallReceipt>(resumed.Recover(resumed.Target()));
        Assert.Equal(receipt.Job, recovered.Job);
        Assert.Equal(receipt.Sha256, recovered.Sha256);
        Assert.Equal(receipt.FilesSha256, recovered.FilesSha256);
        Assert.Equal(plan.Id, receipt.Job);
        Assert.Equal(wharf ? 32L : null, receipt.Build);
        Assert.False(File.Exists(Path.Combine(game, "obsolete.txt")));
        Assert.Equal("notes", File.ReadAllText(Path.Combine(game, "modified-obsolete.txt")));
        Assert.Equal("progress", File.ReadAllText(save));
        Assert.Equal("mod", File.ReadAllText(mod));
        Assert.Equal("../saved-elsewhere.dat", new FileInfo(link).LinkTarget);
        Assert.Equal(usePackage ? "new-settings" : "my-settings", File.ReadAllText(Path.Combine(game, "settings.ini")));
        Assert.Contains("updated", File.ReadAllText(Path.Combine(game, "game.sh")));
        var newOriginals = ItchOriginalFiles.Read(StoreDirectoryDeletionHelper.CaptureDirectory(game), receipt);
        Assert.Equal(usePackage, newOriginals.ContainsKey("settings.ini"));
        Assert.DoesNotContain("saves/game.dat", newOriginals.Keys);
        var pending = plan with { State = DownloadState.Completed, Revision = receipt.Sha256, Reason = DownloadReason.SavePending };
        Assert.Throws<InvalidOperationException>(() => new ItchInstallation(root.RootPath, pending).ReleaseStaging());
        // A crash during cleanup may leave some retired entries already removed.
        File.Delete(Path.Combine(candidate.Directory.Path, "obsolete.txt"));
        new ItchInstallation(root.RootPath, pending with { Reason = DownloadReason.None }).ReleaseStaging();
        Assert.False(Directory.Exists(candidate.Directory.Path));
        Assert.False(Directory.Exists(work.Path));
        Assert.Equal("progress", File.ReadAllText(save));
        Assert.Equal("linked progress", File.ReadAllText(linkedSave));
    }

    [Fact]
    public async Task LegacyAndFileDirectoryConflictsConservativelyPreserveTheOldTree()
    {
        using var root = new TemporaryDirectory();
        var first = await InitialInstall(root, null);
        var game = root.GetPath("games/Game");
        first = first with { Version = 0, FilesSha256 = null };
        File.WriteAllText(Path.Combine(game, ItchPackageExtractor.ReceiptName), JsonSerializer.Serialize(first));
        File.Delete(Path.Combine(game, ItchOriginalFiles.Name));
        root.CreateFile("games/Game/data/user.dat", "keep directory");
        root.CreateFile("games/Game/prefs", "keep file");
        var job = PlanReplacement(root, first, null, "legacy", new()
        {
            ["game.sh"] = "#!/bin/sh\necho unchanged configuration\n", ["data"] = "new leaf", ["prefs/default.ini"] = "new directory"
        });
        var install = new ItchInstallation(root.RootPath, job);
        var target = install.Target();
        var old = install.OpenPrevious(target).Directory;
        var work = await install.OpenWorkAsync(target, default);
        using var source = install.OpenPackage(work);
        var package = await source.HashAsync(null, null, default);
        var candidate = install.Extract(target, work, source, default);
        var merge = new ItchReplacementTree(old, first, candidate, default);
        Assert.Equal(new[] { "data", "game.sh", "prefs" }, merge.Conflicts.Select(conflict => conflict.Incoming));
        merge.Merge(ItchConflictResolution.KeepExisting, default);
        var receipt = install.PublishReplacement(target, work, candidate, merge, package, first.Launch, source);
        Assert.Equal("old", File.ReadAllText(Path.Combine(game, "obsolete.txt")));
        Assert.Equal("keep directory", File.ReadAllText(Path.Combine(game, "data/user.dat")));
        Assert.Equal("keep file", File.ReadAllText(Path.Combine(game, "prefs")));
        Assert.Empty(ItchOriginalFiles.Read(StoreDirectoryDeletionHelper.CaptureDirectory(game), receipt));
    }

    [Fact]
    public async Task AChangeAfterPreparationLeavesTheOldTreeInPlaceAndPreExchangeRecoveryCanRetry()
    {
        using var root = new TemporaryDirectory();
        var first = await InitialInstall(root, 30);
        var job = PlanReplacement(root, first, 30, "reinstall", new() { ["game.sh"] = "#!/bin/sh\necho retry\n" });
        var install = new ItchInstallation(root.RootPath, job);
        var target = install.Target();
        var old = install.OpenPrevious(target).Directory;
        var work = await install.OpenWorkAsync(target, default);
        using var source = install.OpenPackage(work);
        var package = await source.HashAsync(null, null, default);
        var candidate = install.Extract(target, work, source, default);
        var merge = new ItchReplacementTree(old, first, candidate, default);
        merge.Merge(ItchConflictResolution.KeepExisting, default);
        var changed = root.CreateFile("games/Game/late.txt", "keep");
        Assert.Equal(ItchFailure.ItchTreeChanged, Assert.Throws<ItchException>(() =>
            install.PublishReplacement(target, work, candidate, merge, package, first.Launch, source)).Failure);
        Assert.True(File.Exists(Path.Combine(work.Path, "exchange.json")));
        var recovered = new ItchInstallation(root.RootPath, job with { ItchCommitStarted = true });
        Assert.Null(recovered.Recover(recovered.Target()));
        var next = recovered.Extract(target, work, source, default);
        var nextMerge = new ItchReplacementTree(old, first, next, default);
        nextMerge.Merge(ItchConflictResolution.KeepExisting, default);
        var receipt = recovered.PublishReplacement(target, work, next, nextMerge, package, first.Launch, source);
        Assert.Equal(job.Id, receipt.Job);
        Assert.Equal("keep", File.ReadAllText(changed));
    }

    [Fact]
    public async Task CleanupStopsIfTheRetiredTreeHasLateUserChanges()
    {
        using var root = new TemporaryDirectory();
        var first = await InitialInstall(root, null);
        var job = PlanReplacement(root, first, null, "new", new() { ["game.sh"] = "#!/bin/sh\necho new\n" });
        var install = new ItchInstallation(root.RootPath, job);
        var target = install.Target();
        var old = install.OpenPrevious(target).Directory;
        var work = await install.OpenWorkAsync(target, default);
        using var source = install.OpenPackage(work);
        var package = await source.HashAsync(null, null, default);
        var candidate = install.Extract(target, work, source, default);
        var merge = new ItchReplacementTree(old, first, candidate, default);
        merge.Merge(ItchConflictResolution.KeepExisting, default);
        var receipt = install.PublishReplacement(target, work, candidate, merge, package, first.Launch, source);
        var changed = Path.Combine(candidate.Directory.Path, "late-save.txt");
        File.WriteAllText(changed, "late save");
        var completed = new ItchInstallation(root.RootPath, job with { State = DownloadState.Completed, Revision = receipt.Sha256 });
        Assert.Equal(ItchFailure.ItchTreeChanged, Assert.Throws<ItchException>(completed.ReleaseStaging).Failure);
        Assert.Equal("late save", File.ReadAllText(changed));
        Assert.Equal(receipt.Job, completed.Recover(target)?.Job);
        Assert.True(File.Exists(Path.Combine(candidate.Directory.Path, "game.sh")));
    }

    [Fact]
    public async Task AProcessUsingTheGameFolderBlocksExchangeAndAnAbsentTargetDoesNotFallBack()
    {
        using var root = new TemporaryDirectory();
        var first = await InitialInstall(root, null);
        var game = root.GetPath("games/Game");
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", "-c \"sleep 20\"")
        {
            WorkingDirectory = game, UseShellExecute = false
        })!;
        try { Assert.True(ItchInstallation.IsInUse(game)); }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        var job = PlanReplacement(root, first, null, "new", new() { ["game.sh"] = "#!/bin/sh\necho new\n" });
        Directory.Move(root.GetPath("games"), root.GetPath("disconnected"));
        Assert.Equal(ItchFailure.TargetUnavailable,
            Assert.Throws<ItchException>(() => new ItchInstallation(root.RootPath, job).Target()).Failure);
        Assert.False(Directory.Exists(root.GetPath("Library/itchio")));
        Assert.Contains("echo old", File.ReadAllText(root.GetPath("disconnected/Game/game.sh")));
    }

    [Fact]
    public async Task PortableReplacementRetainsLaunchRunnerAndPrefixSettings()
    {
        using var root = new TemporaryDirectory();
        var first = await InitialInstall(root, 31);
        var downgrade = PlanReplacement(root, first, 30, "previous", new() { ["game.sh"] = "#!/bin/sh\nexit 0\n" }, older: true);
        Assert.True(DownloadQueueStore.IsValid(downgrade));
        Assert.False(DownloadQueueStore.IsValid(downgrade with { Itch = downgrade.Itch! with
            { Replacement = downgrade.Itch.Replacement! with { ConfirmedOlder = false } } }));
        Assert.False(DownloadQueueStore.IsValid(downgrade with { Automatic = true }));
        var item = new MediaItem
        {
            Id = first.Item, Title = "Example", LauncherPath = "Tools/custom-wrapper", WorkingDirectory = "games/Game",
            RunnerVersionId = "custom-runner", LauncherArgs = "--custom {file}", PrefixPath = "Prefixes/example",
            Files = [new MediaFileRef { Kind = MediaFileKind.LibraryRelative, Index = 1, Path = "games/Game/game.sh" }]
        };
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = "games/Game";
        var files = item.Files;
        var next = first with { Job = downgrade.Id, Build = 30, Sha256 = new string('B', 64) };
        DesktopItchWorkflow.ApplyReplacementReceipt(item, next);
        Assert.Same(files, item.Files);
        Assert.Equal("games/Game", item.CustomFields[CustomFieldKeyHelper.StoreInstallPath]);
        Assert.Equal(next.Sha256, item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
        Assert.Equal("Tools/custom-wrapper", item.LauncherPath);
        Assert.Equal("games/Game", item.WorkingDirectory);
        Assert.Equal("custom-runner", item.RunnerVersionId);
        Assert.Equal("--custom {file}", item.LauncherArgs);
        Assert.Equal("Prefixes/example", item.PrefixPath);
    }

    [Fact]
    public async Task ManualQueueWaitsForItsGameAndKeepsTheRetiredFilesUntilTheLibrarySaveIsConfirmed()
    {
        using var root = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = await InitialInstall(root, 30);
        var replacement = PlanReplacement(root, first, 31, "queued", new() { ["game.sh"] = "#!/bin/sh\necho updated\n" });
        var manager = new DownloadManagerService(root.GetPath("State", "downloads.json"), new RecordingErrorService(),
            TimeProvider.System, itchDataRoot: root.RootPath);
        var applied = new TaskCompletionSource<(InstalledGameVersion Installation, string Parked)>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(new() { GameplayDownloads = GameplayDownloadMode.Continue }, async (execution, ct) =>
        {
            Assert.True(execution.MayInstall);
            if (!execution.BeginInstallation())
                return new(DownloadState.WaitingForGame, DownloadReason.GameActive);
            var install = new ItchInstallation(root.RootPath, execution.Job);
            var target = install.Target();
            var old = install.OpenPrevious(target).Directory;
            var work = await install.OpenWorkAsync(target, ct);
            using var source = install.OpenPackage(work);
            var package = await source.HashAsync(null, null, ct);
            var candidate = install.Extract(target, work, source, ct);
            var merge = new ItchReplacementTree(old, first, candidate, ct);
            merge.Merge(ItchConflictResolution.KeepExisting, ct);
            var receipt = install.PublishReplacement(target, work, candidate, merge, package, first.Launch, source);
            var installed = new InstalledGameVersion(receipt.Item, DownloadStore.Itch, receipt.ProductKey, receipt.Sha256, receipt.Platform,
                Receipt: new(receipt.Job.ToString("N"), receipt.Sha256, StoreInstallationReceipt.Hash(install.StoredPath)));
            applied.SetResult((installed, candidate.Directory.Path));
            return new(DownloadState.Completed, DownloadReason.SavePending, Installation: installed);
        });
        try
        {
            using (manager.BeginGameplaySession(first.Item, selected: false))
            {
                Assert.True(manager.Enqueue(first.Item, DownloadStore.Itch, DownloadKind.Update, platform: "linux",
                    storeGameId: first.Game, itch: replacement.Itch));
                while (Assert.Single(manager.Snapshot()).Job.State != DownloadState.WaitingForGame)
                    await Task.Delay(10, timeout.Token);
                Assert.Contains("echo old", File.ReadAllText(root.GetPath("games/Game/game.sh")));
                Assert.False(applied.Task.IsCompleted);
            }
            var (installation, parked) = await applied.Task.WaitAsync(timeout.Token);
            while (Assert.Single(manager.Snapshot()).Job.Reason != DownloadReason.SavePending)
                await Task.Delay(10, timeout.Token);
            Assert.True(Directory.Exists(parked));
            Assert.False(manager.Change(Assert.Single(manager.Snapshot()).Job.Id, DownloadAction.Remove));
            manager.SetPublishedInstallations([installation]);
            while (Directory.Exists(parked))
                await Task.Delay(10, timeout.Token);
            Assert.Equal(DownloadReason.None, Assert.Single(manager.Snapshot()).Job.Reason);
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }
    }

    [Fact]
    public async Task KillingThePublisherAfterTheExchangeCanRecoverTheNewReceiptWithoutStartingOver()
    {
        using var root = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = await InitialInstall(root, 30);
        var job = PlanReplacement(root, first, 31, "child", new() { ["game.sh"] = "#!/bin/sh\necho updated\n" });
        var fixture = root.CreateFile("itch-publication-fixture.json", JsonSerializer.Serialize(job));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { typeof(ItchReplacementTests).Assembly.Location, "--itch-replacement-probe", root.RootPath, fixture })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        string? retired;
        try
        {
            retired = await child.StandardOutput.ReadLineAsync(timeout.Token);
            if (retired == null)
                Assert.Fail(await child.StandardError.ReadToEndAsync(timeout.Token));
            Assert.True(Directory.Exists(retired));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(timeout.Token);
        }
        Assert.NotEqual(0, child.ExitCode);
        var recovery = new ItchInstallation(root.RootPath, job with { ItchCommitStarted = true });
        var updated = Assert.IsType<ItchInstallReceipt>(recovery.Recover(recovery.Target()));
        Assert.Equal(job.Id, updated.Job);
        Assert.Equal(31L, updated.Build);
        Assert.Contains("updated", File.ReadAllText(root.GetPath("games/Game/game.sh")));
        Assert.Contains("old", File.ReadAllText(Path.Combine(retired!, "game.sh")));
        new ItchInstallation(root.RootPath, job with { State = DownloadState.Completed, Revision = updated.Sha256 }).ReleaseStaging();
        Assert.False(Directory.Exists(retired));
    }

    internal static async Task<int> RunPublicationProbeAsync(string directory, string fixture)
    {
        var root = Path.GetFullPath(directory);
        if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(root).StartsWith("retromind-tests-", StringComparison.Ordinal) ||
            fixture != Path.Combine(root, "itch-publication-fixture.json"))
            return 2;
        var job = JsonSerializer.Deserialize<DownloadJob>(await File.ReadAllTextAsync(fixture));
        if (job?.Itch?.Replacement == null || !DownloadQueueStore.IsValid(job))
            return 2;
        var install = new ItchInstallation(root, job);
        var target = install.Target();
        var previous = install.OpenPrevious(target);
        var work = await install.OpenWorkAsync(target, default);
        using var input = install.OpenPackage(work);
        var package = await input.HashAsync(null, null, default);
        var candidate = install.Extract(target, work, input, default);
        var plan = new ItchReplacementTree(previous.Directory, previous.Receipt, candidate, default);
        plan.Merge(ItchConflictResolution.KeepExisting, default);
        install.PublishReplacement(target, work, candidate, plan, package, previous.Receipt.Launch, input);
        Console.WriteLine(candidate.Directory.Path);
        Console.Out.Flush();
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }

    [Fact]
    public async Task OversizedExpansionIsRefusedOnTheSelectedVolumeBeforeAnyPublication()
    {
        using var root = new TemporaryDirectory();
        var first = await InitialInstall(root, null);
        var game = root.GetPath("games/Game");
        Assert.True(StoreDiskSpaceHelper.TryGetAvailableBytes(game, out var free));
        var declared = Math.Max(1L, free - StoreDiskSpaceHelper.FreeSpaceReserveBytes + 1);
        if (declared > 256L * 1024 * 1024 * 1024)
            return; // Above this limit the archive-size guard applies before the volume-space guard.
        var job = PlanReplacement(root, first, null, "declared-size", new() { ["game.sh"] = "#!/bin/sh\nexit 0\n" });
        var path = root.GetPath("oversized.tar");
        var header = new byte[512];
        "large-file"u8.CopyTo(header);
        header[156] = (byte)'0';
        header[124] = 0x80;
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(128, 8), declared);
        header.AsSpan(148, 8).Fill((byte)' ');
        Encoding.ASCII.GetBytes(Convert.ToString(header.Sum(value => (int)value), 8).PadLeft(6, '0')).CopyTo(header, 148);
        header[154] = 0;
        File.WriteAllBytes(path, header);
        job = job with { Itch = job.Itch! with { LocalSource = ItchLocalPackageSource.Capture(root.RootPath, path, true) } };
        var install = new ItchInstallation(root.RootPath, job);
        var target = install.Target();
        var work = await install.OpenWorkAsync(target, default);
        using var source = install.OpenPackage(work);
        await source.HashAsync(null, null, default);
        Assert.Equal(ItchFailure.InsufficientSpace, Assert.Throws<ItchException>(() => install.Extract(target, work, source, default)).Failure);
        Assert.Contains("echo old", File.ReadAllText(Path.Combine(game, "game.sh")));
        Assert.Equal(first.Job, ItchInstallation.ReadReceipt(StoreDirectoryDeletionHelper.CaptureDirectory(game))?.Job);
    }

    internal static async Task<ItchInstallReceipt> InitialInstall(TemporaryDirectory root, long? build)
    {
        var folder = root.CreateDirectory("games");
        var source = CreateArchive(root, "original", new()
        {
            ["game.sh"] = "#!/bin/sh\necho old\n", ["settings.ini"] = "defaults", ["obsolete.txt"] = "old", ["modified-obsolete.txt"] = "old"
        });
        var selection = Selection(build);
        var plan = ItchDownloadPlan.Create(root.RootPath, selection, null, Path.Combine(folder, "Game")) with
            { LocalSource = ItchLocalPackageSource.Capture(root.RootPath, source, true) };
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Itch, DownloadKind.Installation, "", false, false, false,
            DownloadState.Queued, Platform: "linux", StoreGameId: "101", Itch: plan);
        var install = new ItchInstallation(root.RootPath, job);
        var target = install.Target();
        var work = await install.OpenWorkAsync(target, default);
        using var input = install.OpenPackage(work);
        var package = await input.HashAsync(null, null, default);
        var candidate = install.Extract(target, work, input, default);
        return install.Publish(target, candidate, package, new("game.sh", "", []), input);
    }

    internal static DownloadJob PlanReplacement(TemporaryDirectory root, ItchInstallReceipt previous, long? build, string name,
        Dictionary<string, string> files, bool older = false)
    {
        var path = root.GetPath("games/Game");
        var inode = LinuxFileSystemHelper.ReadEntryIdentity(path)!.Value.Inode;
        var plan = ItchDownloadPlan.Create(root.RootPath, Selection(build), null, path,
            replacement: new(previous.Job, previous.Sha256, inode, previous.Upload, previous.Build, null, older),
            storedReplacementPath: "games/Game") with
        { LocalSource = ItchLocalPackageSource.Capture(root.RootPath, CreateArchive(root, name, files), true) };
        return new(Guid.NewGuid(), previous.Item, DownloadStore.Itch, DownloadKind.Update, "", false, false, false,
            DownloadState.Queued, Platform: "linux", StoreGameId: previous.Game, Itch: plan);
    }

    private static ItchPackageSelection Selection(long? build) => new(42, Guid.NewGuid(),
        new(201, build, "game.zip", 0, null, true, false, ItchUploadStatus.Ready), "linux");

    private static string CreateArchive(TemporaryDirectory root, string name, Dictionary<string, string> files)
    {
        var path = root.GetPath(name + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (file, contents) in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(file).Open());
            writer.Write(contents);
        }
        return path;
    }
}
