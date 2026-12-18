using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    [Theory]
    [InlineData("all")]
    [InlineData("subset")]
    [InlineData("missing")]
    [InlineData("retry")]
    [InlineData("unknown")]
    [InlineData("base-only")]
    [InlineData("existing")]
    [InlineData("standalone-dlc")]
    [InlineData("standalone-shared")]
    [InlineData("standalone-linked")]
    [InlineData("standalone-save")]
    [InlineData("standalone-save-abort")]
    [InlineData("standalone-published")]
    [InlineData("standalone-interrupt")]
    [InlineData("standalone-retry")]
    [InlineData("standalone-abort")]
    [InlineData("standalone-game-removed")]
    [InlineData("standalone-target-replaced")]
    [InlineData("standalone-game-changed")]
    [InlineData("standalone-source-removed")]
    [InlineData("standalone-source-changed")]
    [InlineData("standalone-start-save-fails")]
    [InlineData("standalone-remount")]
    [InlineData("clean")]
    [InlineData("save")]
    [InlineData("save-abort")]
    [InlineData("crash")]
    [InlineData("dependent")]
    [InlineData("independent")]
    [InlineData("abort")]
    public async Task ArchiveFamilyRunsTheSelectedVersionsFromTheSharedArchiveInOfflineProcesses(string scenario)
    {
        using var root = new TemporaryDirectory();
        var standalone = scenario.StartsWith("standalone-", StringComparison.Ordinal);
        var remount = scenario == "standalone-remount";
        if (remount && Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var medium = remount ? new StandaloneArchiveMedium(root) : null;
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new FamilyResponses(false) { LocalArchiveFixture = true };
        using var http = new HttpClient(transport);
        var archive = new GogArchiveManifestStore();
        var settings = new AppSettings
        {
            Downloads = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", LimitToTimeWindow = true,
                AutomaticUpdates = AutomaticUpdateMode.Disabled }),
        };
        root.CreateDirectory("Offline", FamilyTitle);
        var library = new MediaDataService();
        var node = new MediaNode("Games") { Id = "games" };
        if (scenario is "existing" or "clean" || standalone)
        {
            var destination = root.CreateDirectory("Library", "Games", "Installed Wartales");
            var start = root.CreateFile("Library/Games/Installed Wartales/start.sh", "#!/bin/sh\nexit 0\n");
            root.CreateFile("Library/Games/Installed Wartales/installed-mod", "keep for an ordinary reinstall");
            var item = new MediaItem { Id = "installed", Title = FamilyTitle, Description = "Manual metadata",
                WorkingDirectory = destination, Files = [new() { Path = start, Kind = MediaFileKind.Absolute }] };
            item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
            item.CustomFields[CustomFieldKeyHelper.StoreGameId] = FamilyGame;
            item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = destination;
            item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = "linux";
            item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = "previous";
            item.GogDlcInstallations = [new() { ProductId = "509", Title = "Old add-on", Platform = "linux" }];
            GogInstallDirectorySafety.WriteMarker(destination, item);
            node.Items.Add(item);
            item.CustomFields[CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage] = "en";
            if (standalone)
            {
                var otherStart = scenario == "standalone-shared" ? start :
                    root.CreateFile("Library/Games/Separate Wartales/start.sh", "#!/bin/sh\nexit 0\n");
                var otherPath = Path.GetDirectoryName(otherStart)!;
                var separate = new MediaItem { Id = "separate", Title = FamilyTitle, WorkingDirectory = otherPath,
                    Files = [new() { Path = otherStart, Kind = MediaFileKind.Absolute }],
                    CustomFields = new(item.CustomFields) };
                separate.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = otherPath;
                separate.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = "later";
                separate.GogDlcInstallations = [new() { ProductId = "508", Title = "Keep this add-on", Platform = "linux",
                    InstalledVersion = "1.5" }];
                if (scenario == "standalone-linked")
                    separate.CustomFields.Remove(CustomFieldKeyHelper.StoreInstallPath);
                if (scenario != "standalone-shared")
                    GogInstallDirectorySafety.WriteMarker(otherPath, separate);
                node.Items.Add(separate);
            }
        }
        await library.SaveJsonAsync(library.Serialize([node]));
        using (var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService()))
        {
            var service = provider.GetRequiredService<GogQueuedDownloadService>();
            foreach (var (id, title) in FamilyDlcs.Prepend((FamilyGame, FamilyTitle)))
            {
                var saved = await archive.SaveAsync(settings.Downloads, await archive.LoadAsync(settings.Downloads),
                    new(id, title, FamilyTitle, id == FamilyGame ? null : FamilyGame));
                Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
            }
            foreach (var (id, title) in FamilyDlcs.Prepend((FamilyGame, FamilyTitle)))
            {
                await Publish(id, title);
                if (id is FamilyGame or "501")
                {
                    transport.Changed = id;
                    await Publish(id, title);
                    transport.Changed = null;
                }
            }

            async Task Publish(string id, string title)
            {
                var job = new DownloadJob(Guid.NewGuid(), "archive-" + id, DownloadStore.Gog, DownloadKind.OfflineInstaller, "",
                    false, true, false, DownloadState.Queued, Platform: "linux", StoreGameId: id,
                    ArchiveTarget: GogArchiveTarget.Capture(settings.Downloads));
                var outcome = await service.DownloadAsync(new(job, settings.Downloads, false, _ => { }, () => false,
                    QueueManagesGogStaging: true), id, GogInstallPlatform.Linux, null, null, default, title);
                Assert.Equal(DownloadState.Completed, outcome.State);
                if (id is FamilyGame or "501")
                    root.CreateFile(id + (transport.Changed == id ? "-new" : "-old"),
                        (await archive.LoadOverviewAsync(settings.Downloads)).Receipts.Last(receipt => receipt.Assignment.ProductId == id &&
                            receipt.PackageRevision == outcome.ResolvedRevision).GenerationId);
            }
        }
        root.CreateFile("local-archive-settings.json", JsonSerializer.Serialize(settings));
        if (scenario is "retry" or "unknown" or "clean" or "dependent" or "independent" or "abort")
            root.CreateFile("fail-502", "");
        if (scenario is "save" or "save-abort" or "standalone-save" or "standalone-save-abort")
            root.CreateFile("fail-save-501", "");
        if (scenario is "standalone-retry" or "standalone-abort")
            root.CreateFile("fail-501", "");
        if (scenario == "standalone-interrupt")
            root.CreateFile("hold-501", "");
        var receipts = (await archive.LoadOverviewAsync(settings.Downloads)).Receipts;
        if (medium != null)
        {
            var oldest = receipts.Single(receipt => receipt.GenerationId == File.ReadAllText(root.GetPath("501-old")));
            var path = root.GetPath("Offline", oldest.Assignment.RelativePath, oldest.FileName);
            var json = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            json["schemaVersion"] = 3;
            json.Remove("layout");
            json["files"]![0]!["fileIdentity"]!.AsObject().Remove("mode");
            File.WriteAllText(path, json.ToJsonString());
            Assert.False(Assert.Single((await archive.LoadOverviewAsync(settings.Downloads)).Receipts,
                receipt => receipt.GenerationId == oldest.GenerationId).Files[0].RecordedFileIdentity.HasMode);
        }
        if (scenario == "missing")
            root.CreateFile("change-after-selection", receipts.Single(receipt => receipt.Assignment.ProductId == "503").SourceDirectory);
        if (medium != null)
        {
            await Child("standalone-prepared");
            medium.Disconnect();
            await Child("resume-standalone-no-medium");
            medium.ConnectForeign();
            await Child("resume-standalone-foreign-medium");
            Assert.Empty(Directory.GetFileSystemEntries(medium.Foreign));
            medium.Disconnect();
            medium.Reconnect();
            await Child("resume-standalone-remount");
        }
        else if (scenario is "standalone-game-removed" or "standalone-target-replaced" or "standalone-game-changed" or
            "standalone-source-removed" or "standalone-source-changed")
        {
            await Child("standalone-prepared");
            var job = ReadStoredJob(root);
            Assert.Equal(DownloadState.Queued, job.State);
            var target = root.GetPath("Library/Games/Separate Wartales");
            var source = root.GetPath("Offline", job.GogPlan!.Base.Archive!.Directory, "setup.sh");
            if (scenario is "standalone-source-removed" or "standalone-source-changed")
            {
                var previous = File.ReadAllBytes(source);
                var time = File.GetLastWriteTimeUtc(source);
                if (scenario == "standalone-source-removed")
                    File.Delete(source);
                else
                {
                    var changed = previous.ToArray();
                    changed[^2] ^= 1;
                    File.WriteAllBytes(source, changed);
                    File.SetLastWriteTimeUtc(source, time);
                }
                await Child("resume-standalone-rejected");
                File.WriteAllBytes(source, previous);
            }
            else
            {
                var saved = await library.LoadAsync();
                var game = saved.Single().Items.Single(item => item.Id == "separate");
                switch (scenario)
                {
                    case "standalone-game-removed":
                        saved.Single().Items.Remove(game);
                        break;
                    case "standalone-game-changed":
                        game.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = "changed";
                        break;
                    case "standalone-target-replaced":
                        Directory.Move(target, target + "-old");
                        root.CreateFile("Library/Games/Separate Wartales/start.sh", "#!/bin/sh\nexit 0\n");
                        GogInstallDirectorySafety.WriteMarker(target, game);
                        break;
                }
                await library.SaveJsonAsync(library.Serialize(saved));
                await Child("resume-standalone-rejected");
            }
        }
        else
            await Child(scenario);
        if (scenario is "retry" or "unknown" or "clean" or "dependent" or "independent" or "abort")
        {
            File.Delete(root.GetPath("fail-502"));
            if (scenario == "clean")
                root.CreateFile("Library/Games/Installed Wartales/added-after-base", "");
            if (scenario is "dependent" or "independent")
            {
                using var queue = new DownloadQueueStore(QueuePath(root));
                var stored = queue.Load();
                var job = Assert.Single(stored.Jobs);
                var plan = job.GogPlan!;
                var other = plan.Dlcs!.Single(part => part.Product == "503");
                queue.Save([job with { GogPlan = plan.WithComponent(other with { Requires = scenario == "dependent" ? ["502"] : [] }) }],
                    stored.IsPaused);
            }
            await Child("resume-" + scenario);
        }
        if (scenario is "save" or "save-abort" or "standalone-save" or "standalone-save-abort")
        {
            Directory.Delete(root.GetPath("retromind_tree.tmp"));
            File.Delete(root.GetPath("fail-save-501"));
            await Child("resume-" + scenario);
        }
        if (scenario == "crash")
            await Child("resume-crash");
        if (scenario == "standalone-published")
            await Child("resume-standalone-published");
        if (scenario is "standalone-retry" or "standalone-abort")
        {
            File.Delete(root.GetPath("fail-501"));
            await Child("resume-" + scenario);
        }
        if (scenario == "standalone-interrupt")
        {
            await WaitForInterruptedInstallerAsync();
            await Child("resume-standalone-interrupt");
        }
        Assert.All(receipts, receipt => Assert.True(File.Exists(root.GetPath("Offline", receipt.Assignment.RelativePath, receipt.FileName))));

        async Task WaitForInterruptedInstallerAsync()
        {
            root.CreateFile("interrupt-501", "");
            using var timeout = new CancellationTokenSource(Timeout);
            while (!File.Exists(root.GetPath("interrupted-501")))
                await Task.Delay(20, timeout.Token);
        }

        async Task Child(string mode)
        {
            var process = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var value in new[] { GetType().Assembly.Location, "--gog-local-archive-family-probe", root.RootPath, mode })
                process.ArgumentList.Add(value);
            var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(process, TimeSpan.FromSeconds(45));
            var expected = mode switch
            {
                "crash" or "standalone-prepared" => 76,
                "save" or "save-abort" or "standalone-save" or "standalone-save-abort" => 77,
                "standalone-interrupt" => 78,
                "standalone-published" => 79,
                _ => 0
            };
            Assert.True(code == expected, stdout + stderr);
            Console.Write(stdout);
        }
    }

    private sealed class StandaloneArchiveMedium : IDisposable
    {
        private readonly string _mount;
        private readonly string _contents;
        private readonly string _spare;
        private readonly ulong _mountId;
        private bool _connected;

        internal StandaloneArchiveMedium(TemporaryDirectory root)
        {
            _mount = root.CreateDirectory("Offline");
            _contents = root.CreateDirectory("archive-medium");
            _spare = root.CreateDirectory("archive-spare");
            Foreign = root.CreateDirectory("foreign-medium");
            Connect(_contents);
            _mountId = LinuxFileSystemHelper.ReadEntryIdentity(_mount)!.Value.MountId;
        }

        internal string Foreign { get; }
        internal void ConnectForeign() => Connect(Foreign);
        internal void Reconnect()
        {
            GogArchiveManifestTests.MountCommand("mount", "--bind", _spare, _spare);
            try { Connect(_contents); }
            finally { GogArchiveManifestTests.MountCommand("umount", _spare); }
            Assert.NotEqual(_mountId, LinuxFileSystemHelper.ReadEntryIdentity(_mount)!.Value.MountId);
        }

        private void Connect(string source)
        {
            GogArchiveManifestTests.MountCommand("mount", "--bind", source, _mount);
            _connected = true;
        }

        internal void Disconnect()
        {
            if (!_connected)
                return;
            GogArchiveManifestTests.MountCommand("umount", _mount);
            _connected = false;
        }

        public void Dispose() => Disconnect();
    }

    internal static async Task<int> RunLocalArchiveFamilyProbeAsync(string path, string scenario)
    {
        var root = new TemporaryDirectory(path);
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null),
            ("RETROMIND_TEST_GOG_FAILURES", path));
        using var denied = new DeniedFamilyRequests();
        using var http = new HttpClient(denied);
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(root.GetPath("local-archive-settings.json")))!;
        var calls = root.GetPath("installer-calls");
        var standalone = scenario.Contains("standalone-", StringComparison.Ordinal);
        using var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService(), authenticated: false,
            queueCheckpoint: stage =>
            {
                if (scenario == "standalone-prepared" && stage == DownloadQueueCheckpoint.Synced &&
                    ReadStoredJob(root) is { State: DownloadState.Queued, GogPlan.IsStandaloneDlc: true })
                    Environment.Exit(76);
                if (scenario == "standalone-start-save-fails" && stage == DownloadQueueCheckpoint.BeforeDirectorySync &&
                    File.Exists(QueuePath(root)) && ReadStoredJob(root).GogPlan?.Base.State == GogInstallComponentState.Started)
                    throw new IOException("Synthetic failure while saving the installer start.");
                if (scenario == "crash" && stage == DownloadQueueCheckpoint.Synced && File.Exists(calls) &&
                    File.ReadAllLines(calls).SequenceEqual(["123", "501"]) &&
                    ReadStoredJob(root).GogPlan!.Dlcs!.Single(part => part.Product == "501").State == GogInstallComponentState.Applied)
                    Environment.Exit(76);
            });
        var manager = provider.GetRequiredService<DownloadManagerService>();
        var archiveWindow = new TaskCompletionSource<GogArchiveInventoryViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approvals = 0;
        ManagedTestWindows? windows = null;
        MainWindowViewModel? vm = null;
        try
        {
            await UiThreadHelper.InvokeAsync(async () =>
            {
                windows = new ManagedTestWindows(window =>
                {
                    try
                    {
                        if (window.GetType() == typeof(Window) && window.Content is StackPanel stack &&
                            stack.Children.OfType<ListBox>().FirstOrDefault() is { } targets)
                        {
                            targets.SelectedIndex = standalone && scenario != "standalone-shared" ? 1 : 0;
                            ConfirmWindow(window);
                            return;
                        }
                        switch (window.DataContext)
                        {
                            case DownloadManagerViewModel downloads:
                                downloads.ShowGameArchive.Execute(null);
                                break;
                            case GogArchiveInventoryViewModel archive:
                                archiveWindow.TrySetResult(archive);
                                break;
                            case LocalMediaSetupViewModel setup:
                                if (standalone)
                                {
                                    Assert.Null(setup.ArchiveDlcs);
                                    setup.Arguments = "--destination " + LaunchCommandLineHelper.QuoteIfNeeded(setup.Destination);
                                    ConfirmWindow(window);
                                    break;
                                }
                                var selection = Assert.IsType<ArchiveDlcSelectionViewModel>(setup.ArchiveDlcs);
                                Assert.Equal(3, selection.Rows.Count);
                                selection.SelectCompatible.Execute(null);
                                Assert.All(selection.Rows, row => Assert.False(row.Selected));
                                foreach (var row in selection.Rows.Where(row => scenario != "base-only" &&
                                             (scenario != "subset" || row.Product != "502")))
                                {
                                    if (row.Product == "501")
                                        row.SelectedVariant = row.Variants.Single(variant =>
                                            variant.Archive.Receipt.GenerationId == File.ReadAllText(root.GetPath("501-old")));
                                    row.Selected = true;
                                }
                                if (scenario == "base-only")
                                    setup.Arguments = "--destination " + LaunchCommandLineHelper.QuoteIfNeeded(setup.Destination);
                                if (scenario == "clean")
                                    selection.Clean = true;
                                if (scenario == "missing")
                                {
                                    var removed = root.GetPath("Offline", File.ReadAllText(root.GetPath("change-after-selection")), "setup.sh");
                                    var modifiedTime = File.GetLastWriteTimeUtc(removed);
                                    var bytes = File.ReadAllBytes(removed);
                                    bytes[^2] ^= 1;
                                    File.WriteAllBytes(removed, bytes);
                                    File.SetLastWriteTimeUtc(removed, modifiedTime);
                                }
                                ConfirmWindow(window);
                                break;
                            case LocalInstallFinishViewModel finish:
                                Assert.Contains(finish.Candidates, candidate => candidate.Path.EndsWith("start.sh", StringComparison.Ordinal));
                                window.Close(true);
                                break;
                            case string when window is ConfirmView:
                                approvals++;
                                window.Close(true);
                                break;
                            case string when window is InfoView:
                                window.Close();
                                break;
                        }
                    }
                    catch (Exception ex) { callbackFailure.TrySetException(ex); window.Close(); }
                });
                windows.AttachDesktopLifetime();
                vm = provider.GetRequiredService<MainWindowViewModel>();
                await vm.LoadData();
                Assert.False(vm.IsLibraryLoading);
                if (scenario == "standalone-published")
                {
                    var tracker = Assert.IsType<LibraryChangeTracker>(typeof(MainWindowViewModel)
                        .GetField("_libraryTracker", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(vm));
                    tracker.LibraryPublished += (_, _) =>
                    {
                        if (ReadStoredJob(root).GogPlan?.Base.State == GogInstallComponentState.AppliedPendingSave)
                            Environment.Exit(79);
                    };
                }
                if (!scenario.StartsWith("resume-", StringComparison.Ordinal))
                {
                    if (scenario == "all") vm.OpenGameArchiveCommand.Execute(null);
                    else vm.OpenDownloadsCommand.Execute(null);
                }
            });
            if (!scenario.StartsWith("resume-", StringComparison.Ordinal))
            {
                var model = await archiveWindow.Task.WaitAsync(Timeout);
                await WaitUntilAsync(() => model.OverviewProducts.Count > 0);
                await UiThreadHelper.InvokeAsync(async () =>
                {
                    var product = standalone ? "501" : FamilyGame;
                    model.SelectedOverviewProduct = model.OverviewProducts.Single(row => row.Id == product);
                    model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row =>
                        row.Key == File.ReadAllText(root.GetPath(product + "-old")));
                    Assert.True(model.InstallSelectedArchive.CanExecute(null), model.ArchiveInstallProblem);
                    await model.InstallSelectedArchive.ExecuteAsync(null);
                }).WaitAsync(Timeout);
                if (standalone)
                    return await AssertStandaloneAsync();
                if (scenario == "base-only")
                {
                    await WaitUntilAsync(() => manager.Snapshot().SingleOrDefault().Job is { State: DownloadState.Completed });
                    var completed = Assert.Single(manager.Snapshot()).Job;
                    Assert.Empty(completed.GogPlan!.Dlcs!);
                    Assert.Equal(["123"], File.ReadAllLines(calls));
                    var installed = Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items);
                    Assert.Equal(completed.GogPlan.Base.Completion, StoreInstallationReceipt.ReadLocalArchive(installed)?.Receipt);
                    Assert.Equal("1.0", installed.CustomFields[CustomFieldKeyHelper.LocalArchiveVersion]);
                    Assert.Equal(0, denied.Count);
                    return 0;
                }
            }
            else
            {
                if (standalone)
                    return await AssertStandaloneAsync();
                var job = Assert.Single(manager.Snapshot()).Job;
                Assert.Equal(DownloadState.RepairRequired, job.State);
                Assert.True(manager.IsGogArchiveSourceInUse(job.GogPlan!.Base.Archive!.Archive, job.GogPlan.Base.Archive.Directory));
                Assert.False(DownloadManagerService.CanDecideGogRecovery(job, GogInstallDecision.Redownload));
                if (scenario == "resume-unknown")
                {
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Skip));
                    await WaitUntilAsync(() => manager.Snapshot().Single().Job is { State: DownloadState.RepairRequired,
                        GogPlan.Decision: GogInstallDecision.None });
                    var skipped = manager.Snapshot().Single().Job;
                    Assert.True(DownloadManagerService.CanDecideGogRecovery(skipped, GogInstallDecision.AcceptUnknown));
                    Assert.False(DownloadManagerService.CanDecideGogRecovery(skipped, GogInstallDecision.Continue));
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.AcceptUnknown));
                }
                else if (scenario == "resume-dependent")
                {
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Skip));
                    await WaitUntilAsync(() => manager.Snapshot().Single().Job is { State: DownloadState.RepairRequired,
                        GogPlan.Decision: GogInstallDecision.None });
                    var skipped = manager.Snapshot().Single().Job;
                    Assert.Equal(GogInstallProblem.Prerequisite, skipped.GogPlan!.Dlcs!.Single(part => part.Product == "503").Problem);
                    Assert.False(DownloadManagerService.CanDecideGogRecovery(skipped, GogInstallDecision.AcceptUnknown));
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.ReleaseBlocked));
                }
                else if (scenario == "resume-independent")
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Skip));
                else if (scenario == "resume-abort")
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Abandon));
                else if (scenario == "resume-save-abort")
                {
                    Assert.True(job.GogPlan.StopAfterCurrent);
                    Assert.True(job.GogPlan.HasPendingSave);
                    Assert.True(manager.IsGogArchiveSourceInUse(job.GogPlan.Base.Archive!.Archive, job.GogPlan.Base.Archive.Directory));
                    Assert.False(DownloadManagerService.CanDecideGogRecovery(job, GogInstallDecision.Continue));
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Save));
                }
                else if (scenario == "resume-save")
                {
                    Assert.True(job.GogPlan.HasPendingSave);
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Save));
                    await WaitUntilAsync(() => manager.Snapshot().Single().Job is { State: DownloadState.RepairRequired,
                        GogPlan.HasPendingSave: false, GogPlan.Decision: GogInstallDecision.None });
                    Assert.Equal(["123", "501"], File.ReadAllLines(calls));
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Continue));
                }
                else if (scenario == "resume-crash")
                {
                    Assert.Equal(["123", "501"], File.ReadAllLines(calls));
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Continue));
                }
                else
                    Assert.True(manager.DecideGogRecovery(job.Id, GogInstallDecision.Retry));
            }
            await WaitUntilAsync(() => manager.Snapshot().SingleOrDefault().Job is
                { State: DownloadState.Completed or DownloadState.RepairRequired or DownloadState.Cancelled,
                    GogPlan.Decision: GogInstallDecision.None });
            var finished = manager.Snapshot().Single().Job;
            Assert.Equal(scenario switch
            {
                "missing" or "retry" or "unknown" or "clean" or "save" or "save-abort" or "dependent" or "independent" or "abort" => DownloadState.RepairRequired,
                "resume-abort" or "resume-save-abort" => DownloadState.Cancelled,
                _ => DownloadState.Completed
            }, finished.State);
            Assert.NotNull(finished.GogPlan!.Local);
            Assert.Null(finished.ArchiveInstallAuthorization);
            Assert.Equal(0, denied.Count);
            Assert.Equal(scenario switch
            {
                "missing" => [],
                "subset" => new[] { "123", "501", "503" },
                "retry" or "unknown" or "clean" or "dependent" or "independent" or "abort" or "resume-dependent" or "resume-abort" =>
                    new[] { "123", "501", "502" },
                "save" or "save-abort" or "resume-save-abort" => new[] { "123", "501" },
                "resume-retry" or "resume-clean" => new[] { "123", "501", "502", "502", "503" },
                _ => new[] { "123", "501", "502", "503" }
            }, File.Exists(calls) ? File.ReadAllLines(calls) : []);
            if (scenario == "missing")
            {
                Assert.Equal(DownloadReason.GogPreparedSourceUnavailable, finished.Reason);
                Assert.False(finished.GogPlan.HasStarted);
            }
            else
            {
                var item = Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items);
                var startedGenerations = File.ReadAllLines(root.GetPath("installer-generations"));
                Assert.Equal(["123:old", "501:old"], startedGenerations[..2]);
                var existing = scenario is "existing" or "clean" or "resume-clean";
                Assert.Equal(existing ? FamilyGame : null, GogMediaItemStateHelper.TryGetGameId(item));
                Assert.Equal(finished.GogPlan.Base.Completion, StoreInstallationReceipt.ReadLocalArchive(item)?.Receipt);
                Assert.Equal(finished.GogPlan.Dlcs!.Count(part => part.IsSatisfied),
                    item.GogDlcInstallations?.Count(part => FamilyDlcs.Any(dlc => dlc.Id == part.ProductId) && !part.Incomplete) ?? 0);
                if (existing)
                {
                    Assert.Equal("installed", item.Id);
                    Assert.Equal("Manual metadata", item.Description);
                    Assert.Equal(root.GetPath("Library/Games/Installed Wartales"), item.WorkingDirectory);
                    Assert.Equal(scenario == "existing", File.Exists(root.GetPath("Library/Games/Installed Wartales/installed-mod")));
                    Assert.Equal(scenario != "existing", item.GogDlcInstallations!.Single(part => part.ProductId == "509").Incomplete);
                    if (scenario == "resume-clean")
                        Assert.True(File.Exists(root.GetPath("Library/Games/Installed Wartales/added-after-base")));
                }
            }
            Assert.Equal(File.ReadAllText(root.GetPath("123-old")), finished.GogPlan.Base.Archive!.Generation);
            Assert.Equal(File.ReadAllText(root.GetPath("501-old")), finished.GogPlan.Dlcs!.Single(part => part.Product == "501").Archive!.Generation);
            if (scenario is "resume-unknown" or "resume-dependent" or "resume-independent")
            {
                Assert.Equal(DownloadReason.GogInstallationLimited, finished.Reason);
                Assert.Equal(scenario == "resume-unknown", finished.GogPlan.DependencyApproval != null);
            }
            Console.WriteLine($"E7b.5 archive {scenario}: ({finished.State}/{finished.Reason}), GOG={denied.Count}, " +
                $"starts={(File.Exists(calls) ? string.Join(',', File.ReadAllLines(calls)) : "")}");
            if (scenario is "save" or "save-abort")
            {
                Assert.True(finished.GogPlan.HasPendingSave);
                if (scenario == "save-abort")
                {
                    Assert.True(manager.DecideGogRecovery(finished.Id, GogInstallDecision.Abandon));
                    Assert.True(manager.Snapshot().Single().Job.GogPlan!.HasPendingSave);
                    Assert.True(manager.IsGogArchiveSourceInUse(finished.GogPlan.Base.Archive!.Archive,
                        finished.GogPlan.Base.Archive.Directory));
                }
                // Preserve the unsaved result in the queue, as after a process abort.
                Environment.Exit(77);
            }
            return 0;
        }
        finally
        {
            if (vm != null)
            {
                await UiThreadHelper.InvokeAsync(vm.PrepareAndFlushForCloseAsync);
                await vm.CleanupAsync();
            }
            if (windows != null)
                await UiThreadHelper.InvokeAsync(windows.Dispose);
        }

        async Task<int> AssertStandaloneAsync()
        {
            if (callbackFailure.Task.IsCompleted)
                await callbackFailure.Task;
            if (scenario == "standalone-shared")
            {
                Assert.Empty(manager.Snapshot());
                Assert.False(File.Exists(calls));
                Assert.Equal(1, approvals);
                return 0;
            }
            if (scenario == "standalone-start-save-fails")
            {
                await WaitUntilAsync(() => manager.PersistenceFailed);
                Assert.False(File.Exists(calls));
                Assert.Equal(0, denied.Count);
                Console.WriteLine("Standalone DLC start checkpoint rejected, starts=0, GOG=0.");
                return 0;
            }
            if (scenario == "standalone-interrupt")
            {
                await WaitUntilAsync(() => File.Exists(root.GetPath("running-501")));
                var started = ReadStoredJob(root);
                Assert.Equal(GogInstallComponentState.Started, started.GogPlan!.Base.State);
                Assert.True(manager.IsGogArchiveSourceInUse(started.GogPlan.Base.Archive!.Archive, started.GogPlan.Base.Archive.Directory));
                using var writer = File.OpenRead(root.GetPath("Offline", GogArchiveManifest.LeaseName));
                Assert.False(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(writer));
                Assert.Equal(0, denied.Count);
                Environment.Exit(78);
            }

            if (scenario is "resume-standalone-foreign-medium" or "resume-standalone-remount")
            {
                await WaitUntilAsync(() => manager.Snapshot().Single().Job.State == DownloadState.RepairRequired);
                Assert.True(manager.DecideGogRecovery(manager.Snapshot().Single().Job.Id, GogInstallDecision.Continue));
            }
            var completed = scenario is "standalone-dlc" or "standalone-linked" or "resume-standalone-published" or
                "resume-standalone-remount";
            var cancelled = scenario == "resume-standalone-abort";
            var initial = completed ? DownloadState.Completed : cancelled ? DownloadState.Cancelled : DownloadState.RepairRequired;
            await WaitUntilAsync(() => manager.Snapshot().SingleOrDefault().Job is { GogPlan.Decision: GogInstallDecision.None } job &&
                job.State == initial);
            var stopped = manager.Snapshot().Single().Job;
            var plan = stopped.GogPlan!;
            var part = Assert.Single(plan.Components);
            Assert.True(plan.IsStandaloneDlc);
            Assert.Equal("501", part.Product);
            Assert.Equal(FamilyGame, part.Parent);
            Assert.Equal("separate", stopped.ItemId);
            Assert.Null(stopped.ArchiveInstallAuthorization);
            Assert.False(DownloadManagerService.CanDecideGogRecovery(stopped, GogInstallDecision.Redownload));
            Assert.False(DownloadManagerService.CanDecideGogRecovery(stopped, GogInstallDecision.Skip));
            Assert.Equal(initial == DownloadState.RepairRequired,
                manager.IsGogArchiveSourceInUse(part.Archive!.Archive, part.Archive.Directory));
            var launches = scenario is "resume-standalone-rejected" or "resume-standalone-no-medium" or
                "resume-standalone-foreign-medium" ? 0 : 1;
            if (scenario == "resume-standalone-no-medium")
                Assert.Equal(DownloadReason.ArchiveVolumeMissing, stopped.Reason);
            if (scenario == "resume-standalone-foreign-medium")
                Assert.Equal(DownloadReason.ArchiveVolumeDifferent, stopped.Reason);
            Assert.Equal(launches, File.Exists(calls) ? File.ReadAllLines(calls).Length : 0);

            if (scenario is "standalone-save" or "standalone-save-abort" or "resume-standalone-save" or "resume-standalone-save-abort")
            {
                Assert.Equal(DownloadReason.SavePending, stopped.Reason);
                Assert.Equal(GogInstallComponentState.AppliedPendingSave, part.State);
                Assert.NotNull(part.Completion);
                if (scenario == "standalone-save-abort")
                {
                    Assert.True(manager.DecideGogRecovery(stopped.Id, GogInstallDecision.Abandon));
                    Assert.True(ReadStoredJob(root).GogPlan!.StopAfterCurrent);
                    Assert.True(manager.IsGogArchiveSourceInUse(part.Archive.Archive, part.Archive.Directory));
                }
                if (!scenario.StartsWith("resume-", StringComparison.Ordinal))
                {
                    Assert.Equal(0, denied.Count);
                    Console.WriteLine($"Standalone {scenario}: queue {new FileInfo(QueuePath(root)).Length} B, starts=1, GOG=0.");
                    Environment.Exit(77);
                }
                Assert.Equal(scenario == "resume-standalone-save-abort", plan.StopAfterCurrent);
                Assert.True(manager.DecideGogRecovery(stopped.Id, GogInstallDecision.Save));
                completed = true;
            }
            if (scenario == "resume-standalone-retry")
            {
                Assert.Equal(GogInstallComponentState.Failed, part.State);
                Assert.True(manager.DecideGogRecovery(stopped.Id, GogInstallDecision.Retry));
                completed = true;
                launches = 2;
            }
            if (scenario == "standalone-abort")
            {
                Assert.True(manager.DecideGogRecovery(stopped.Id, GogInstallDecision.Abandon));
                cancelled = true;
            }
            if (scenario == "resume-standalone-interrupt")
            {
                Assert.Equal(GogInstallComponentState.Uncertain, part.State);
                Assert.Equal(DownloadReason.GogInstallationUncertain, stopped.Reason);
                Assert.False(DownloadManagerService.CanDecideGogRecovery(stopped, GogInstallDecision.Retry));
                Assert.False(DownloadManagerService.CanDecideGogRecovery(stopped, GogInstallDecision.Save));
            }

            if (completed || cancelled)
                await WaitUntilAsync(() => manager.Snapshot().Single().Job.State ==
                    (completed ? DownloadState.Completed : DownloadState.Cancelled));
            Assert.Equal(!completed && !cancelled, manager.IsGogArchiveSourceInUse(part.Archive.Archive, part.Archive.Directory));
            var items = Assert.Single(await new MediaDataService().LoadAsync()).Items;
            var other = items.Single(item => item.Id == "installed");
            Assert.Equal("previous", other.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
            Assert.Equal("509", Assert.Single(other.GogDlcInstallations!).ProductId);
            if (items.SingleOrDefault(item => item.Id == "separate") is { } target)
            {
                Assert.Equal(scenario == "resume-standalone-rejected" &&
                    target.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] == "changed" ? "changed" : "later",
                    target.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
                Assert.Equal("1.5", target.GogDlcInstallations!.Single(dlc => dlc.ProductId == "508").InstalledVersion);
                var installed = target.GogDlcInstallations!.Where(dlc => dlc.ProductId == "501").ToArray();
                if (completed)
                {
                    var addon = Assert.Single(installed);
                    Assert.Equal("1.0", addon.InstalledVersion);
                    Assert.Equal(manager.Snapshot().Single().Job.GogPlan!.Base.Completion,
                        StoreInstallationReceipt.ReadLocalArchiveDlc(target, addon)?.Receipt);
                }
                else
                    Assert.Empty(installed);
            }
            Assert.Equal(Enumerable.Repeat("501", launches), File.Exists(calls) ? File.ReadAllLines(calls) : []);
            Assert.Equal(scenario.StartsWith("resume-", StringComparison.Ordinal) ? 0 : 1, approvals);
            Assert.Equal(0, denied.Count);
            Console.WriteLine($"Standalone {scenario}: queue {new FileInfo(QueuePath(root)).Length} B, starts={launches}, GOG={denied.Count}.");
            return 0;
        }

        async Task WaitUntilAsync(Func<bool> predicate)
        {
            using var timeout = new CancellationTokenSource(Timeout);
            while (!predicate())
            {
                if (callbackFailure.Task.IsCompleted)
                    await callbackFailure.Task;
                try { await Task.Delay(20, timeout.Token); }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"{scenario}: {string.Join(", ", manager.Snapshot().Select(row => $"{row.Job.State}/{row.Job.Reason}"))} " +
                        $"installer starts={(File.Exists(calls) ? string.Join(',', File.ReadAllLines(calls)) : "")}");
                }
            }
        }

        static void ConfirmWindow(Window window) => Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.IsDefault)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
