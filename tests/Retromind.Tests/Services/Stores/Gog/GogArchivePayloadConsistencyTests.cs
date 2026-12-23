using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    [Theory]
    [InlineData(false, "valid")]
    [InlineData(false, "missing")]
    [InlineData(false, "changed")]
    [InlineData(false, "receipt")]
    [InlineData(true, "valid")]
    [InlineData(true, "legacy")]
    [InlineData(true, "missing")]
    [InlineData(true, "changed")]
    public async Task MissingArchiveReverifiesStagingAndKeepsTheRecoveryReference(bool providerVerified, string condition)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var installerGets = 0;
        using var client = CreateArchiveFixture(providerVerified, () => "1.0", () => installerGets++);
        var service = await CreateAuthenticatedServiceAsync(client);
        var package = (await service.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux))!;
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        var jobId = Guid.NewGuid();
        var original = await service.DownloadInstallerPackageAsync(package, staging, null, null, null, default, queueJobId: jobId);
        var revision = GogInstallerArchive.GetRevision(package);
        var payloadRevision = original.LocalPayload?.Revision ?? revision;
        var job = new DownloadJob(jobId, "fixture", DownloadStore.Gog, DownloadKind.Update, revision,
            false, false, false, DownloadState.Failed, DownloadReason.ArchiveVolumeMissing, PayloadReady: true,
            Platform: "linux", StoreGameId: "123", PayloadRevision: condition == "legacy" ? null : payloadRevision);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var originalArchive = root.GetPath("Offline");
        var disconnected = root.GetPath("Disconnected");
        Directory.Move(originalArchive, disconnected);

        switch (condition)
        {
            case "missing":
                File.Delete(original.EntryFilePath);
                break;
            case "changed":
                await File.WriteAllTextAsync(original.EntryFilePath, "old!");
                break;
            case "receipt":
                var receipt = GogInstallerPayload.ReceiptPath(staging, revision);
                await File.WriteAllTextAsync(receipt, """{"Version":2}""");
                break;
        }

        var path = root.GetPath("State", "downloads.json");
        using (var seed = new DownloadQueueStore(path))
        {
            seed.Load();
            seed.Save([job]);
        }

        var queue = new GogQueuedDownloadService(service);
        var validated = condition is "valid" or "legacy";
        var first = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedStaging = 0;
        try
        {
            first.Changed += () =>
            {
                if (Volatile.Read(ref checkedStaging) != 0 && first.Snapshot().Any(row => row.Job.State == DownloadState.Failed &&
                        row.Job.PayloadReady == validated && row.Job.Reason == DownloadReason.ArchiveVolumeMissing))
                    complete.TrySetResult();
            };
            first.Start(settings, async (execution, ct) =>
            {
                var outcome = await queue.DownloadAsync(execution, "123", GogInstallPlatform.Linux, null, null, ct, "Fixture");
                Volatile.Write(ref checkedStaging, 1);
                return outcome;
            });
            Assert.True(first.Change(job.Id, DownloadAction.Retry));
            await complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await first.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            first.Release();
        }

        using var store = new DownloadQueueStore(path);
        var row = Assert.Single(store.Load().Jobs);
        Assert.Equal(validated, row.PayloadReady);
        Assert.Equal(payloadRevision, row.PayloadRevision);
        Assert.Equal(revision, row.Revision);
        Assert.Equal(1, installerGets);
        Assert.False(Directory.Exists(originalArchive));
        Assert.Equal(condition != "missing", File.Exists(original.EntryFilePath));
        if (condition == "receipt")
            Assert.True(File.Exists(GogInstallerPayload.ReceiptPath(staging, revision)));

        Directory.Move(disconnected, originalArchive);
        var ready = await queue.DownloadAsync(new(row, settings, false, _ => { }, () => true), "123",
            GogInstallPlatform.Linux, null, null, CancellationToken.None, "Fixture");
        Assert.Equal(validated ? DownloadState.InstallationPending : DownloadState.Failed, ready.State);
        Assert.Equal(1, installerGets);
        Assert.Equal(revision, ready.ResolvedRevision);
        if (validated)
            Assert.Equal(payloadRevision, ready.PayloadRevision);
        else
        {
            Assert.Equal(DownloadReason.GogArchiveStagingProtected, ready.Reason);
            Assert.Equal(condition != "missing", File.Exists(original.EntryFilePath));
            if (condition == "changed")
                Assert.Equal("old!", await File.ReadAllTextAsync(original.EntryFilePath));
        }
    }

    [Fact]
    public async Task CancellingAReplacementTransferStillReportsItsResolvedRevision()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var cancellation = new CancellationTokenSource();
        using var client = CreateArchiveFixture(true, () => "2.0", cancellation.Cancel);
        var service = await CreateAuthenticatedServiceAsync(client);
        var package = (await service.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux))!;
        var revision = GogInstallerArchive.GetRevision(package);
        var old = new string('A', 64);
        var job = new DownloadJob(Guid.NewGuid(), "fixture", DownloadStore.Gog, DownloadKind.Update, old,
            false, false, false, DownloadState.Downloading, PayloadReady: true, PayloadRevision: old);
        var execution = new DownloadExecution(job, new DownloadSettings(), false, _ => { }, () => true);

        var outcome = await new GogQueuedDownloadService(service).DownloadAsync(execution, "123",
            GogInstallPlatform.Linux, null, null, cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(revision, outcome.ResolvedRevision);
        Assert.False(outcome.PayloadReady);
        Assert.Null(outcome.PayloadRevision);
    }

    [Fact]
    public async Task ProviderVerifiedArchiveReturnsTheRevisionItProvedEvenWithAnOldPayloadReference()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var installerGets = 0;
        using var client = CreateArchiveFixture(true, () => "2.0", () => installerGets++);
        var service = await CreateAuthenticatedServiceAsync(client);
        var package = (await service.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux))!;
        var revision = GogInstallerArchive.GetRevision(package);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var archive = GogInstallerArchive.GetPackageDirectory(settings, package, gameTitle: "Fixture");
        Directory.CreateDirectory(archive);
        await File.WriteAllTextAsync(Path.Combine(archive, "setup.sh"), "game");
        var old = new string('A', 64);
        var job = new DownloadJob(Guid.NewGuid(), "fixture", DownloadStore.Gog, DownloadKind.Update, revision,
            false, false, false, DownloadState.Paused, PayloadReady: true, PayloadRevision: old);
        var result = await new GogQueuedDownloadService(service).DownloadAsync(new(job, settings, false, _ => { }, () => true),
            "123", GogInstallPlatform.Linux, null, null, CancellationToken.None, "Fixture");

        Assert.Equal(DownloadState.InstallationPending, result.State);
        Assert.Equal(DownloadReason.ManualGogInstallation, result.Reason);
        Assert.Equal(revision, result.ResolvedRevision);
        Assert.Equal(revision, result.PayloadRevision);
        var archived = Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(revision, archived.PackageRevision);
        Assert.Equal("game", await File.ReadAllTextAsync(Path.Combine(archive, "setup.sh")));
        var prepared = await service.DownloadInstallerPackageAsync(package, root.GetPath("prepared"), null, null, null,
            CancellationToken.None, archiveDirectory: archive, requireCachedPayload: true,
            preparedPayloadRevision: result.PayloadRevision, archiveVolume: GogArchiveVolume.Validate(settings));
        Assert.Equal("game", await File.ReadAllTextAsync(prepared.EntryFilePath));
        Assert.Equal(0, installerGets);
    }

    private static HttpClient CreateArchiveFixture(bool providerVerified, Func<string> version, Action installerGet) =>
        new(new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => TokenResponse(),
            "/products/123" => JsonResponse(System.Text.Json.JsonSerializer.Serialize(new
            {
                downloads = new { installers = new[] { new
                {
                    os = "linux", language = "en", version = version(),
                    files = new[] { new { downlink = "https://api.gog.com/first", size = 4 } }
                } } }
            })),
            "/first" => providerVerified
                ? JsonResponse("""{"downlink":"https://cdn.gog.test/setup.sh","checksum":"https://cdn.gog.test/checksum.xml"}""")
                : JsonResponse("""{"downlink":"https://cdn.gog.test/setup.sh"}"""),
            "/checksum.xml" => ChecksumResponse("game"u8.ToArray()),
            "/setup.sh" => PackageData(installerGet),
            _ => throw new InvalidOperationException("Unexpected API fixture request.")
        }));

    private static HttpResponseMessage PackageData(Action installerGet)
    {
        installerGet();
        return BytesResponse("game"u8.ToArray());
    }
}
