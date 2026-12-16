using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    private const int CrashChunk = 128 * 1024;
    private const int CrashPackagePartSize = 3 * CrashChunk;

    [Theory]
    [InlineData(false, false, false, false, 1)]
    [InlineData(false, false, true, true, 1)]
    [InlineData(false, true, false, false, 1)]
    [InlineData(false, true, true, true, 1)]
    [InlineData(true, false, false, true, 1)]
    [InlineData(true, false, true, false, 1)]
    [InlineData(true, true, false, true, 1)]
    [InlineData(true, true, true, false, 1)]
    [InlineData(false, true, false, false, 3)]
    [InlineData(true, false, true, false, 3)]
    public async Task HardInterruptedQueueTransferCanRestartWithoutChangingTheProtectedPart(
        bool resumed, bool providerChecksum, bool multipart, bool reenqueue, int interruptions)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var job = CrashJob(Guid.NewGuid());
        var firstPartBytes = multipart ? CrashPackagePartSize : 0;
        using var client = CrashFixture(providerChecksum, multipart);
        var installer = await CreateAuthenticatedServiceAsync(client);
        var package = Assert.IsType<GogInstallerPackage>(await installer.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux));
        var revision = GogInstallerArchive.GetRevision(package);
        var baseStage = GogInstallerArchive.GetStagingDirectory(package);
        var interruptedFile = Path.Combine(baseStage, (multipart ? "setup-1.bin" : "setup.sh") + ".part");
        if (resumed)
        {
            using var pause = new CancellationTokenSource();
            await RunCrashJob(installer, job, progress =>
            {
                if (progress.Bytes >= firstPartBytes + CrashChunk)
                    pause.Cancel();
            }, pause.Token);
            Assert.True(pause.IsCancellationRequested);
            Assert.Equal(CrashChunk, new FileInfo(interruptedFile).Length);
        }

        var protectedParts = new List<(string Path, Retromind.Helpers.LinuxFileSystemHelper.EntryIdentity? Identity, byte[] Bytes)>();
        for (var index = 0; index < interruptions; index++)
        {
            var continues = index == 0 && resumed;
            await StopActiveDownloadAsync(root, job, continues, providerChecksum, multipart);
            var attempt = GogInterruptedStaging.PathForAttempt(baseStage, job.Id, index);
            var part = Path.Combine(attempt, Path.GetFileName(interruptedFile));
            var bytes = await File.ReadAllBytesAsync(part);
            Assert.Equal(continues ? 2 * CrashChunk : CrashChunk, bytes.Length);
            protectedParts.Add((part, Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(part), bytes));
        }
        var next = CrashJob(reenqueue ? Guid.NewGuid() : job.Id) with { Revision = revision };
        var restarted = await CreateAuthenticatedServiceAsync(client);
        var ready = await RunCrashJob(restarted, next, _ => { }, default);
        Assert.Equal(DownloadState.InstallationPending, ready.State);
        Assert.True(ready.PayloadReady);
        var recoveryAttempt = Assert.IsType<int>(ready.GogRecoveryAttempt);
        Assert.Equal(interruptions, recoveryAttempt);
        var staging = GogInstallerArchive.GetKnownStagingDirectory(next with { GogRecoveryAttempt = recoveryAttempt });
        Assert.NotEqual(baseStage, staging);
        Assert.NotNull(staging);
        var prepared = await restarted.DownloadInstallerPackageAsync(package, root.GetPath("installation-staging"), null, null,
            staging, default, requireCachedPayload: true, preparedPayloadRevision: ready.PayloadRevision);
        Assert.Equal(package.Files.Count, prepared.DownloadedFiles.Count);
        Assert.Equal(GogStagingCleanupStatus.Removed, (await restarted.DeleteInstalledQueuedStagingAsync(package,
            queueJobId: next.Id, recoveryAttempt: recoveryAttempt)).Status);
        foreach (var part in protectedParts)
        {
            Assert.Equal(part.Identity, Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(part.Path));
            Assert.Equal(part.Bytes, await File.ReadAllBytesAsync(part.Path));
        }
    }

    private static async Task StopActiveDownloadAsync(TemporaryDirectory root, DownloadJob job, bool resumed,
        bool providerChecksum, bool multipart)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var argument in new[] { typeof(GogInstallServiceDownloadIntegrityTests).Assembly.Location,
            "--gog-active-transfer-probe", root.RootPath, job.Id.ToString(), resumed.ToString(), providerChecksum.ToString(), multipart.ToString() })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        try
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(line == "part-written", line ?? await process.StandardError.ReadToEndAsync());
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    internal static async Task<int> RunActiveTransferProbeAsync(string[] args)
    {
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(args[1], "Retromind.AppImage")));
        var resumed = bool.Parse(args[3]);
        var providerChecksum = bool.Parse(args[4]);
        var multipart = bool.Parse(args[5]);
        var range = false;
        using var client = CrashFixture(providerChecksum, multipart, observeRange: () => range = true);
        var installer = await CreateAuthenticatedServiceAsync(client);
        var written = (multipart ? CrashPackagePartSize : 0) + (resumed ? 2 * CrashChunk : CrashChunk);
        await RunCrashJob(installer, CrashJob(Guid.Parse(args[2])), progress =>
        {
            if (progress.Bytes < written)
                return;
            if (range != resumed)
                throw new InvalidOperationException("The crash fixture reached an unexpected transfer route.");
            Console.WriteLine("part-written");
            _ = Console.ReadLine();
        }, default);
        return 2;
    }

    private static DownloadJob CrashJob(Guid id) =>
        new(id, "fixture", DownloadStore.Gog, DownloadKind.Update, "", false, false, false, DownloadState.Queued,
            Platform: "linux", StoreGameId: "123");

    private static Task<DownloadOutcome> RunCrashJob(GogInstallService installer, DownloadJob job,
        Action<DownloadProgress> progress, CancellationToken ct) =>
        new GogQueuedDownloadService(installer).DownloadAsync(new(job, new DownloadSettings(), false, progress, () => false),
            "123", GogInstallPlatform.Linux, null, null, ct);

    private static HttpClient CrashFixture(bool providerChecksum, bool multipart, Action? observeRange = null)
    {
        var bytes = Enumerable.Repeat((byte)'A', CrashPackagePartSize).ToArray();
        var names = multipart ? new[] { "setup.sh", "setup-1.bin" } : ["setup.sh"];
        return new(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/token")
                return TokenResponse();
            if (path == "/products/123")
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    downloads = new { installers = new[] { new
                    {
                        os = "linux", language = "en", version = "1.0", files = names.Select(name =>
                            new { downlink = "https://api.gog.com/link/" + name, size = bytes.Length })
                    } } }
                }));
            if (path.StartsWith("/link/", StringComparison.Ordinal))
                return JsonResponse(JsonSerializer.Serialize(providerChecksum
                    ? new { downlink = "https://cdn.gog.test/" + Path.GetFileName(path), checksum = "https://cdn.gog.test/checksum.xml" }
                    : (object)new { downlink = "https://cdn.gog.test/" + Path.GetFileName(path) }));
            if (path == "/checksum.xml")
                return ChecksumResponse(bytes);
            if (!names.Contains(Path.GetFileName(path)))
                throw new InvalidOperationException("Unexpected crash fixture request.");
            var offset = request.Headers.Range?.Ranges.Single().From ?? 0;
            var response = BytesResponse(bytes[(int)offset..], offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent);
            response.Headers.ETag = new EntityTagHeaderValue("\"prepared-payload\"");
            if (offset > 0)
            {
                observeRange?.Invoke();
                response.Content.Headers.ContentRange = new(offset, bytes.Length - 1, bytes.Length);
            }
            return response;
        }));
    }
}
