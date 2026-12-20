using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreparedGogInstallReopensTheQueueAndExecutesFromItsBoundSource(bool windows, bool archive)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (settings, prior, _) = await PrepareOfflineFixture(root, windows, archive);
        var queuePath = root.GetPath("Queue", "downloads.json");
        using (var queue = new DownloadQueueStore(queuePath))
        {
            queue.Load();
            queue.Save([prior]);
        }
        var saved = File.ReadAllText(queuePath);
        Assert.DoesNotContain("gog.test", saved, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-query", saved, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("test-access", saved, StringComparison.OrdinalIgnoreCase);
        root.CreateFile("prepared-settings.json", JsonSerializer.Serialize(settings));
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { GetType().Assembly.Location, "--gog-prepared-install-probe",
                     root.RootPath, windows ? "windows" : "linux" })
            info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        Assert.True(child.ExitCode == 0, (await output) + (await error));
        Console.WriteLine(await output);
    }

    internal static async Task<int> RunPreparedInstallProbeAsync(string rootPath, string platform)
    {
        var root = new TemporaryDirectory(rootPath);
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var settings = JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllText(root.GetPath("prepared-settings.json")))!;
        var install = root.GetPath("Game");
        var queuePath = root.GetPath("Queue", "downloads.json");
        var windows = platform == "windows";
        DownloadJob restored;
        using (var newQueue = new DownloadQueueStore(queuePath))
            restored = Assert.Single(newQueue.Load().Jobs);
        var plan = Assert.IsType<GogPreparedInstallPlan>(restored.GogPlan);
        var archive = settings.KeepGogInstallers;
        Assert.Equal(archive, plan.Base.Archive != null);

        var requests = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            throw new HttpRequestException("All GOG operations are blocked after preparation.");
        }));
        var workflow = PreparedWorkflow(root, await CreateAuthenticatedServiceAsync(client));
        using var selected = workflow.OpenPreparedSource(settings, plan.Base, default);
        var opened = selected.Files.DownloadedFiles.ToArray();
        using var monitor = new GogArchiveManifestTests.OpenMonitor(opened);
        var originalStamps = opened.Select(path => LinuxFileSystemHelper.ReadEntryIdentity(path)).ToArray();

        var item = new MediaItem("Game");
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = install;
        GogInstallDirectorySafety.WriteMarker(install, item);
        var bin = root.CreateDirectory("bin");
        using var runner = new EnvironmentVariableScope(("PATH", bin));
        if (windows)
        {
            var wine = root.CreateFile("bin/wine", $$"""
                #!/bin/sh
                set -eu
                test "$(/usr/bin/cat "$PWD/setup-1.bin")" = first
                test "$(/usr/bin/cat "$PWD/setup-2.bin")" = second
                for arg do
                  case "$arg" in
                    /LOG=Z:*) log=$(printf '%s' "${arg#/LOG=Z:}" | /usr/bin/tr '\\' '/') ;;
                  esac
                done
                printf '%s\n' 'Installation process succeeded.' 'Log closed.' > "$log"
                printf game > '{{install}}/game.exe'
                """);
            File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var logs = new List<string>();
        var result = await workflow.RunAsync(new(item, "123", install,
                windows ? GogInstallPlatform.Windows : GogInstallPlatform.Linux, selected.Package, selected.Files.StagingDirectory,
                GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false, false,
                DownloadSettings: settings, TrackBaseGameInstallation: true, RequireCachedPayload: true,
                PreparedPayloadRevision: restored.PayloadRevision, QueuedJob: restored.Id),
            logs.Add, preparedSource: selected);
        Assert.True(result.Success, string.Join(Environment.NewLine, logs));
        Assert.True(File.Exists(Path.Combine(install, windows ? "game.exe" : "play.sh")));
        Assert.Equal(originalStamps, opened.Select(path => LinuxFileSystemHelper.ReadEntryIdentity(path)).ToArray());
        Assert.Equal(selected.Files.StagingDirectory, result.DownloadedPackage!.StagingDirectory);
        Assert.False(Directory.Exists(Path.Combine(install, ".retromind-gog-installers")));
        Assert.Equal(0, requests);
        Console.WriteLine($"E7b.2 execute {platform} {(archive ? "archive" : "staging")}: " +
            $"requests={requests}, parts={opened.Length}, installer-opens={monitor.CountOpens().Values.Sum()}, job-bytes={new FileInfo(queuePath).Length}");
        return 0;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedGogInstallRejectsMissingAndSameSizeChangedParts(bool archive)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (settings, job, _) = await PrepareOfflineFixture(root, windows: true, archive);
        using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Network use during local source validation")));
        var workflow = PreparedWorkflow(root, CreateService(client));
        using var source = workflow.OpenPreparedSource(settings, job.GogPlan!.Base, default);
        var changed = source.Files.DownloadedFiles.Single(path => path.EndsWith("setup-1.bin", StringComparison.Ordinal));
        var lastWrite = File.GetLastWriteTimeUtc(changed);
        await File.WriteAllTextAsync(changed, "alter");
        File.SetLastWriteTimeUtc(changed, lastWrite);
        Assert.ThrowsAny<IOException>(source.Lease.Verify);
        Assert.ThrowsAny<IOException>(() => workflow.OpenPreparedSource(settings, job.GogPlan.Base, default));
        File.Delete(changed);
        Assert.ThrowsAny<IOException>(() => workflow.OpenPreparedSource(settings, job.GogPlan.Base, default));
    }

    [Fact]
    public async Task PreparedGogPlanFitsOneThousandTypicalJobsAndRejectsOversizeAtomically()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (_, prototype, _) = await PrepareOfflineFixture(root, windows: true, archive: false);
        var plan = prototype.GogPlan!;
        var reference = plan.Base.Staging!;
        var jobs = Enumerable.Range(1, DownloadQueueStore.Capacity).Select(index =>
        {
            var id = Guid.NewGuid();
            var proof = new StoreInstallationReceipt(Guid.NewGuid().ToString("N"), plan.Base.Revision,
                StoreInstallationReceipt.Hash($"Library/Games/Game {index}"));
            return prototype with { Id = id, ItemId = $"item{index}", State = DownloadState.Completed,
                GogPlan = plan with { Base = plan.Base with { State = GogInstallComponentState.Applied, Completion = proof,
                    Staging = reference with { Owner = id } } } };
        }).ToArray();
        var path = root.GetPath("Queue", "downloads.json");
        using var store = new DownloadQueueStore(path);
        store.Load();
        store.Save(jobs);
        var saved = File.ReadAllBytes(path);
        Console.WriteLine($"E7b.2 queue typical-jobs={jobs.Length} bytes-with-completions={saved.Length}");
        var staging = GogQueuedStagingRelease.Capture(plan.Base.CreatePackage(plan.Base.Installer!), prototype.Id,
            reference.Attempt, reference.Evidence, plan.Base.Payload);
        Assert.NotNull(staging);
        var pendingJobs = jobs.Select((job, index) => index >= 32 ? job : job with
        {
            Reason = DownloadReason.SavePending,
            PendingInstallation = job.GogPlan!.Base.Completion,
            GogRecoveryAttempt = index + 1,
            GogPlan = job.GogPlan with { Base = job.GogPlan.Base with
                { Staging = job.GogPlan.Base.Staging! with { Attempt = index + 1 } } }
        }).ToArray();
        var releases = pendingJobs.Take(32).Select(job => staging with { JobId = job.Id, Attempt = job.GogRecoveryAttempt }).ToArray();
        store.Save(pendingJobs, pendingGogStaging: releases);
        Console.WriteLine($"E7b.2 queue typical-jobs={jobs.Length} pending-releases={releases.Length} bytes={new FileInfo(path).Length}");
        store.Save(jobs);
        Assert.Throws<InvalidDataException>(() => store.Save([.. jobs, prototype]));
        var large = jobs.Select(job => job with { GogPlan = job.GogPlan! with
        {
            Dlcs = Enumerable.Range(1, 32).Select(index => plan.Base with
            {
                Product = (1000 + index).ToString(),
                State = GogInstallComponentState.Skipped,
                Installer = null,
                Staging = null
            }).ToArray()
        } }).ToArray();
        Assert.All(large, job => Assert.True(DownloadQueueStore.IsValid(job)));
        Assert.Throws<InvalidDataException>(() => store.Save(large));
        Assert.Equal(saved, File.ReadAllBytes(path));
        store.Dispose();
        using var reopened = new DownloadQueueStore(path);
        Assert.Equal(DownloadQueueStore.Capacity, reopened.Load().Jobs.Count);
    }

    [Fact]
    public async Task PreparedGogFamilyQueueReservesCompletionSpaceForMixedMultipartJobs()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (_, prototype, _) = await PrepareOfflineFixture(root, windows: true, archive: false);
        var basis = prototype.GogPlan!.Base;
        GogPreparedArchiveSource archiveSource;
        using (var medium = new TemporaryDirectory())
        using (new EnvironmentVariableScope(("APPIMAGE", medium.GetPath("Retromind.AppImage"))))
        {
            var (_, archived, _) = await PrepareOfflineFixture(medium, windows: true, archive: true);
            archiveSource = Assert.IsType<GogPreparedArchiveSource>(archived.GogPlan!.Base.Archive);
        }
        var digest = new string('A', 64);
        var path = root.GetPath("Queue", "downloads.json");
        using var queue = new DownloadQueueStore(path);
        queue.Load();

        DownloadJob Family(int index, int count, bool applied = false, bool partial = false)
        {
            var id = Guid.NewGuid();
            var parts = Enumerable.Range(1, count).Select(number =>
            {
                var part = basis with { Product = (5000 + number).ToString(), Parent = basis.Product,
                    Title = $"Wartales additional content {number}", Staging = basis.Staging! with { Owner = id } };
                var revision = GogInstallerArchive.GetRevision(part.CreatePackage(part.Installer!));
                part = number % 2 == 0 ? part with { Archive = archiveSource, Staging = null, Installer = null } : part;
                return partial && number == count
                    ? part with { Revision = "", Payload = "", Archive = null, Staging = null, Installer = null,
                        State = GogInstallComponentState.Pending }
                    : Complete(part with { Revision = revision, Payload = revision });
            }).ToArray();
            var entry = Complete(basis with { Staging = basis.Staging! with { Owner = id } });
            var plan = new GogPreparedInstallPlan(2, entry, parts, digest, digest, Clean: applied ? false : null);
            return prototype with { Id = id, ItemId = "family" + index, GogPlan = plan,
                State = applied ? DownloadState.RepairRequired : partial ? DownloadState.Failed : DownloadState.InstallationPending,
                Reason = applied ? DownloadReason.SavePending : DownloadReason.None,
                PendingInstallation = applied ? plan.Base.Completion : null };

            GogPreparedInstallComponent Complete(GogPreparedInstallComponent component) => !applied ? component :
                component with { State = GogInstallComponentState.AppliedPendingSave,
                    Completion = new(Guid.NewGuid().ToString("N"), component.Revision, digest) };
        }

        DownloadJob RecoveryFamily(int index, int count, DownloadState state)
        {
            var job = Family(index, count, applied: true);
            var plan = job.GogPlan!;
            var parts = plan.Dlcs!.Select((part, number) => part with
            {
                State = state == DownloadState.Cancelled && number % 4 == 3 ? GogInstallComponentState.Cancelled :
                    number % 4 == 0 ? GogInstallComponentState.Applied : number % 4 == 1
                    ? GogInstallComponentState.Failed : number % 4 == 2 ? GogInstallComponentState.Skipped :
                      GogInstallComponentState.AppliedPendingSave,
                Completion = number % 4 == 0 || state != DownloadState.Cancelled && number % 4 == 3 ? part.Completion : null,
                Operation = number % 4 == 0 || state != DownloadState.Cancelled && number % 4 == 3
                    ? part.Completion!.Token : Guid.NewGuid().ToString("N"),
                Destination = digest, Previous = digest,
                Problem = number % 4 == 1 ? GogInstallProblem.Installer :
                    number % 4 == 2 ? GogInstallProblem.UserSkipped : GogInstallProblem.None,
                Requires = number % 4 == 0 ? [] : [plan.Dlcs![number - number % 4].Product]
            }).ToArray();
            return job with { State = state, PendingInstallation = null,
                Reason = state == DownloadState.Cancelled ? DownloadReason.None : DownloadReason.SavePending,
                GogPlan = plan with { Base = plan.Base with { State = GogInstallComponentState.Applied }, Dlcs = parts } };
        }

        var sample = new[] { prototype, Family(1, 3), Family(2, 32, partial: true), Family(3, 32, applied: true),
            RecoveryFamily(4, 32, DownloadState.RepairRequired), RecoveryFamily(5, 32, DownloadState.Cancelled) };
        Assert.All(sample, job => Assert.True(DownloadQueueStore.IsValid(job)));
        foreach (var job in sample)
        {
            queue.Save([job]);
            Console.WriteLine($"E7b.4 queue parts={job.GogPlan!.Components.Count()} state={job.State} " +
                $"bytes={new FileInfo(path).Length} reserve={(job.GogPlan.Version == 2 ? DownloadQueueStore.ReservedFamilyBytes(job.GogPlan) : 0)}");
        }
        var mixed = Enumerable.Range(0, 1000).Select(index => index switch
        {
            < 2 => RecoveryFamily(index, 32, index == 0 ? DownloadState.Cancelled : DownloadState.RepairRequired),
            < 4 => Family(index, 32, partial: index % 2 == 0),
            < 39 => Family(index, 3, applied: index % 11 == 0),
            < 420 => prototype with { Id = Guid.NewGuid(), ItemId = "simple" + index },
            _ => prototype with { Id = Guid.NewGuid(), ItemId = "previous" + index, GogPlan = null }
        }).ToArray();
        var sampleRelease = Assert.IsType<GogQueuedStagingRelease>(GogQueuedStagingRelease.Capture(
            basis.CreatePackage(basis.Installer!), prototype.Id, basis.Staging!.Attempt, basis.Staging.Evidence, basis.Payload));
        var releases = Enumerable.Range(1, 32).Select(attempt => sampleRelease with
            { JobId = Guid.NewGuid(), Attempt = attempt }).ToArray();
        queue.Save(mixed, pendingGogStaging: releases);
        var saved = File.ReadAllBytes(path);
        Console.WriteLine($"E7b.4 queue jobs={mixed.Length} releases={releases.Length} bytes={saved.Length} reserve=" +
            mixed.Where(job => job.KeepsPreparedGogSources && job.GogPlan is { Version: 2 })
                .Sum(job => DownloadQueueStore.ReservedFamilyBytes(job.GogPlan!)));
        Assert.Throws<GogQueueCapacityException>(() => queue.Save(Enumerable.Range(0, 1000).Select(index => Family(index, 32)).ToArray()));
        Assert.Equal(saved, File.ReadAllBytes(path));
        queue.Dispose();
        using var restored = new DownloadQueueStore(path);
        var loaded = restored.Load();
        Assert.Equal(1000, loaded.Jobs.Count);
        Assert.Equal(32, loaded.PendingGogStaging!.Count);
    }

    [Fact]
    public async Task PreparedGogInstallDoesNotStartWhenTheQueueCannotCommitTheStart()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (settings, prior, _) = await PrepareOfflineFixture(root, windows: false, archive: false);
        var path = root.GetPath("Queue", "downloads.json");
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([prior]);
        }
        var fail = false;
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System, checkpoint =>
        {
            if (fail && checkpoint == DownloadQueueCheckpoint.BeforeDirectorySync)
                throw new IOException("Synthetic queue sync failure");
        });
        manager.Start(settings, (execution, _) =>
        {
            Assert.True(execution.BeginPreparedGogInstallation!(execution.Job.GogPlan!));
            fail = true;
            observed.SetResult(execution.MarkPreparedGogStarted!());
            return Task.FromResult(new DownloadOutcome(DownloadState.InstallationPending, PayloadReady: true));
        });
        try
        {
            Assert.True(manager.RequestInstallation(prior.Id));
            Assert.False(await observed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(manager.PersistenceFailed);
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }
    }

    [Fact]
    public async Task PreparedGogArchiveSourceIsProtectedWhenTheQueueReopens()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (settings, prior, _) = await PrepareOfflineFixture(root, windows: false, archive: true);
        var path = root.GetPath("Queue", "downloads.json");
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([prior]);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("The prepared job needs explicit confirmation"));
        try
        {
            var source = prior.GogPlan!.Base.Archive!;
            Assert.True(manager.IsGogArchiveSourceInUse(source.Archive, source.Directory));
            Assert.False(manager.IsGogArchiveSourceInUse(source.Archive, "Other"));
            Assert.False(manager.Enqueue(prior.ItemId, DownloadStore.Gog, DownloadKind.Update, new string('A', 64),
                storeGameId: prior.StoreGameId));
            Assert.True(manager.Change(prior.Id, DownloadAction.Cancel));
            Assert.False(manager.IsGogArchiveSourceInUse(source.Archive, source.Directory));
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }
    }

    private static async Task<(DownloadSettings Settings, DownloadJob Job, string Install)> PrepareOfflineFixture(
        TemporaryDirectory root, bool windows, bool archive)
    {
        var install = root.CreateDirectory("Game");
        var platform = windows ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
        var platformName = GogInstallerArchive.GetPlatformName(platform);
        var settings = new DownloadSettings { KeepGogInstallers = archive, GogArchiveDirectory = "Offline" };
        if (archive)
        {
            settings = GogArchiveVolume.Confirm(settings);
            root.CreateDirectory("Offline", "Game");
            var store = new GogArchiveManifestStore();
            await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("123", "Game", "Game"));
        }
        const string linux = """
            #!/bin/sh
            # Makeself fixture
            set -eu
            while [ "$#" -gt 0 ]; do
                if [ "$1" = --destination ]; then
                    printf '#!/bin/sh\nexit 0\n' > "$2/play.sh"
                    exit 0
                fi
                shift
            done
            exit 73
            """;
        var files = windows ? new Dictionary<string, string>
        {
            ["setup.exe"] = "synthetic wrapper", ["setup-1.bin"] = "first", ["setup-2.bin"] = "second"
        } : new() { ["setup.sh"] = linux };
        using var client = new HttpClient(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var name = Path.GetFileName(path);
            return path switch
            {
                "/token" => TokenResponse(),
                "/products/123" => JsonResponse(System.Text.Json.JsonSerializer.Serialize(new
                {
                    title = "Game",
                    downloads = new { installers = new[] { new
                    {
                        os = platformName, id = "fixture", language = "en", version = "1.0",
                        files = files.Select(file => new
                            { downlink = "https://api.gog.com/link/" + file.Key, size = Encoding.UTF8.GetByteCount(file.Value) })
                    } } }
                })),
                _ when path.StartsWith("/link/", StringComparison.Ordinal) => JsonResponse(
                    $$"""{"downlink":"https://cdn.gog.test/data/{{name}}?secret-query=fixture","checksum":"https://cdn.gog.test/hash/{{name}}"}"""),
                _ when path.StartsWith("/hash/", StringComparison.Ordinal) => ChecksumResponse(Encoding.UTF8.GetBytes(files[name])),
                _ when path.StartsWith("/data/", StringComparison.Ordinal) => BytesResponse(Encoding.UTF8.GetBytes(files[name])),
                _ => throw new InvalidOperationException(path)
            };
        }));
        var installer = await CreateAuthenticatedServiceAsync(client);
        var job = new DownloadJob(Guid.NewGuid(), "item", DownloadStore.Gog, DownloadKind.Update, "",
            false, false, false, DownloadState.Queued, Platform: platformName, StoreGameId: "123");
        var outcome = await new GogQueuedDownloadService(installer).DownloadAsync(
            new(job, settings, false, _ => { }, () => true, QueueManagesGogStaging: true),
            "123", platform, install, null, default, "Game");
        Assert.Equal(DownloadState.InstallationPending, outcome.State);
        job = job with { State = outcome.State, Reason = outcome.Reason, PayloadReady = outcome.PayloadReady,
            Revision = outcome.ResolvedRevision!, PayloadRevision = outcome.PayloadRevision, GogPlan = outcome.GogPlan,
            GogRecoveryAttempt = outcome.GogRecoveryAttempt ?? 0 };
        Assert.NotNull(job.GogPlan);
        Assert.True(DownloadQueueStore.IsValid(job));
        return (settings, job, install);
    }

    private static GogInstallerWorkflowService PreparedWorkflow(TemporaryDirectory root, GogInstallService service) =>
        new(service, new GogInstallerExecutionService(new GogInstallerProcessService(), root.GetPath("Library")),
            new ProtonPrefixRelocationService(root.GetPath("Library"), new AppSettings()), root.GetPath("Log"));
}

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task PreparedGogLegacyOrderReconstructsTheExactHistoricalArchiveGeneration(int schema, bool remount)
    {
        if (remount && Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: remount);
        var (original, newer) = await CompleteOddRealmReplacement(fixture, schema);
        WriteHistoricalFixture(fixture, original, schema);
        var job = new DownloadJob(Guid.NewGuid(), "item", DownloadStore.Gog, DownloadKind.Update, original.PackageRevision,
            false, false, false, DownloadState.InstallationPending, PayloadReady: true,
            Platform: "linux", StoreGameId: original.Assignment.ProductId, PayloadRevision: original.PackageRevision);
        var store = new GogArchiveManifestStore();
        var plan = store.ReconstructPreparedInstall(fixture.Settings, job, GogInstallPlatform.Linux, default);
        Assert.NotNull(plan);
        Assert.Equal(original.GenerationId, plan.Base.Archive!.Generation);
        Assert.NotEqual(newer.GenerationId, plan.Base.Archive.Generation);
        if (remount)
            RemountWithSpare(fixture);
        using var source = new GogArchiveManifestStore().OpenPreparedArchive(fixture.Settings, plan.Base, default);
        source.Lease.Verify();
        Assert.Equal(GogArchivePackageReceipt.CurrentSchema, source.Receipt!.SchemaVersion);
        Assert.False(source.Receipt.Files[0].RecordedFileIdentity.HasMode);
        Assert.Equal(original.GenerationId, source.Receipt.GenerationId);
    }
}
