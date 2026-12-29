using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    private const string ResumeETag = "\"release-A\"";

    [Fact]
    public async Task Loopback_ResumeCheckpointsAdvanceAfterTwoPauses()
    {
        const string bytes = "0123456789";
        await using var server = new LoopbackServer(async (request, stream, ct) =>
        {
            if (request.Number == 1)
                await SendAsync(stream, 200, bytes[..4], 10, ct, ResumeETag);
            else if (request.Number == 2)
                await SendAsync(stream, 206, bytes[4..7], 6, ct, ResumeETag, "bytes 4-9/10");
            else
            {
                await SendAsync(stream, 206, bytes[7..], 3, ct, ResumeETag, "bytes 7-9/10");
                return;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        using var temp = new TemporaryDirectory();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var package = LoopbackPackage(server.Uri("/installer"), 10);
        var target = temp.GetPath("setup.sh");
        var receipt = GogInstallerPayload.ReceiptPath(temp.RootPath, GogInstallerArchive.GetRevision(package));

        await PauseAfterWritingAsync(client, package, temp, bytes[..4], 0, 10);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(receipt));
        await PauseAfterWritingAsync(client, package, temp, bytes[..7], 4, 10);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(receipt));

        var progress = new List<GogInstallerDownloadProgress>();
        var result = await CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath,
            new ProgressSink(progress.Add));
        AssertTransferProgress(progress, 7, 10, 10);
        Assert.Equal(bytes, await File.ReadAllTextAsync(target));
        Assert.False(File.Exists(target + ".part"));
        Assert.False(File.Exists(target + ".part.identity"));
        Assert.True(File.Exists(receipt));
        Assert.NotNull(result.LocalPayload);
        Assert.NotNull(result.StagingEvidenceId);
        Assert.Equal(result.StagingEvidenceId, GogStagingEvidence.ReadId(temp.RootPath, package, result.LocalPayload.Revision));
        Assert.Equal(new (string?, string?)[] { (null, null), ("bytes=4-", ResumeETag), ("bytes=7-", ResumeETag) },
            server.Requests.Select(request => (request.Range, request.IfRange)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loopback_ResumeCheckpointsDistinguishUnknownAndReachedTotals(bool reachedTotal)
    {
        long? knownSize = reachedTotal ? 4 : null;
        await using var server = new LoopbackServer(async (request, stream, ct) =>
        {
            if (request.Number == 1)
            {
                await SendAsync(stream, 200, "part", null, ct, ResumeETag);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return;
            }
            if (reachedTotal)
                await SendAsync(stream, 200, "new!", 4, ct);
            else
                await SendAsync(stream, 206, "rest", 4, ct, ResumeETag, "bytes 4-7/8");
        });
        using var temp = new TemporaryDirectory();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var package = LoopbackPackage(server.Uri("/installer"), knownSize);
        var target = temp.GetPath("setup.sh");
        await PauseAfterWritingAsync(client, package, temp, "part", 0, knownSize);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(GogInstallerPayload.ReceiptPath(temp.RootPath, GogInstallerArchive.GetRevision(package))));

        var progress = new List<GogInstallerDownloadProgress>();
        var result = await CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath,
            new ProgressSink(progress.Add));
        AssertTransferProgress(progress, reachedTotal ? 0 : 4, reachedTotal ? 4 : 8, reachedTotal ? 4 : 8);
        Assert.Equal(reachedTotal ? "new!" : "partrest", await File.ReadAllTextAsync(target));
        Assert.NotNull(result.LocalPayload);
        Assert.False(File.Exists(target + ".part"));
        Assert.False(File.Exists(target + ".part.identity"));
        Assert.Equal(new (string?, string?)[] { (null, null), reachedTotal ? (null, null) : ("bytes=4-", ResumeETag) },
            server.Requests.Select(request => (request.Range, request.IfRange)));
    }

    [Fact]
    public async Task Loopback_ResumeCheckpointsRetry416OnlyOnceAndKeepThePreviousTarget()
    {
        await using var server = new LoopbackServer(async (request, stream, ct) =>
        {
            if (request.Path == "/original")
                await SendAsync(stream, 200, "original", 8, ct);
            else if (request.Number == 2)
            {
                await SendAsync(stream, 200, "part", 8, ct, ResumeETag);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            else
                await SendAsync(stream, 416, "", 0, ct);
        });
        using var temp = new TemporaryDirectory();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var original = LoopbackPackage(server.Uri("/original"), 8);
        await CreateService(client).DownloadInstallerPackageAsync(original, temp.RootPath);
        var package = LoopbackPackage(server.Uri("/installer"), 8);
        var target = temp.GetPath("setup.sh");
        var receipt = GogInstallerPayload.ReceiptPath(temp.RootPath, GogInstallerArchive.GetRevision(package));
        var previous = await File.ReadAllBytesAsync(receipt);
        await PauseAfterWritingAsync(client, package, temp, "part", 0, 8);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Equal(2, server.Requests.Count);

        var progress = new List<GogInstallerDownloadProgress>();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService(client)
            .DownloadInstallerPackageAsync(package, temp.RootPath, new ProgressSink(progress.Add)));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, error.StatusCode);
        Assert.Equal(new (string?, string?)[] { ("bytes=4-", ResumeETag), (null, null) },
            server.Requests.Skip(2).Select(request => (request.Range, request.IfRange)));
        Assert.Empty(progress);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Equal(previous, await File.ReadAllBytesAsync(receipt));
        Assert.False(File.Exists(target + ".part"));
        Assert.False(File.Exists(target + ".part.identity"));
        Assert.Null(GogStagingEvidence.ReadId(temp.RootPath, package));
    }

    private static async Task PauseAfterWritingAsync(HttpClient client, GogInstallerPackage package,
        TemporaryDirectory temp, string prefix, long start, long? total, Guid? queueJobId = null)
    {
        using var pause = new CancellationTokenSource();
        var progress = new List<GogInstallerDownloadProgress>();
        var sink = new ProgressSink(update =>
        {
            progress.Add(update);
            if (update.BytesDownloadedCurrentFile == prefix.Length)
                pause.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService(client)
            .DownloadInstallerPackageAsync(package, temp.RootPath, sink, null, null, pause.Token, queueJobId: queueJobId));
        Assert.True(pause.IsCancellationRequested);
        AssertTransferProgress(progress, start, prefix.Length, total);
        var part = temp.GetPath("setup.sh.part");
        Assert.Equal(prefix, await File.ReadAllTextAsync(part));
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(part + ".identity"));
        var saved = document.RootElement;
        Assert.Equal(ResumeETag, saved.GetProperty("ETag").GetString());
        Assert.Equal(total, saved.GetProperty("TotalSize").Deserialize<long?>());
        Assert.Equal(prefix.Length, saved.GetProperty("PartLength").GetInt64());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(prefix))),
            saved.GetProperty("PartSha256").GetString());
        Assert.Null(GogStagingEvidence.ReadId(temp.RootPath, package, queueJobId: queueJobId));
    }

    private static void AssertTransferProgress(List<GogInstallerDownloadProgress> progress, long start, long end, long? total)
    {
        Assert.Equal(start, progress.First().BytesDownloadedCurrentFile);
        Assert.Equal(end, progress.Last().BytesDownloadedCurrentFile);
        Assert.All(progress, update =>
        {
            Assert.Equal(total, update.BytesTotalCurrentFile);
            Assert.Equal(total, update.BytesTotalOverall);
            Assert.Equal(update.BytesDownloadedCurrentFile, update.BytesDownloadedOverall);
            Assert.Equal(update.BytesDownloadedOverall - start, update.NetworkBytesOverall);
        });
    }

    [Theory]
    [InlineData("checksum", true)]
    [InlineData("same", true)]
    [InlineData("changed", true)]
    [InlineData("missing", true)]
    [InlineData("weak-response", true)]
    [InlineData("weak-initial", false)]
    [InlineData("old-part", false)]
    [InlineData("edited-part", false)]
    [InlineData("new-url", false)]
    [InlineData("new-redirect", true)]
    [InlineData("200", true)]
    [InlineData("416", true)]
    [InlineData("wrong-start", true)]
    [InlineData("wrong-end", true)]
    [InlineData("wrong-total", true)]
    [InlineData("wrong-length", true)]
    [InlineData("wrong-unit", true)]
    public async Task Loopback_ResumeEnforcesIdentityAndTheCompleteRangeContract(string scenario, bool attemptsRange)
    {
        const string oldBytes = "OLD!body";
        const string newBytes = "NEW!body";
        const string strong = "\"release-A\"";
        var sameContent = scenario is "same" or "checksum";
        var body = sameContent ? oldBytes : newBytes;

        await using var server = new LoopbackServer((request, stream, ct) =>
        {
            if (request.Path == "/installer" && scenario == "new-redirect")
                return SendAsync(stream, 302, "", 0, ct, location: request.Number == 1 ? "/first" : "/other");
            if (request.IsRange)
            {
                return scenario switch
                {
                    "200" => SendAsync(stream, 200, body, 8, ct, strong),
                    "416" => SendAsync(stream, 416, "", 0, ct),
                    "changed" => SendAsync(stream, 206, "body", 4, ct, "\"release-B\"", "bytes 4-7/8"),
                    "missing" => SendAsync(stream, 206, "body", 4, ct, range: "bytes 4-7/8"),
                    "weak-response" => SendAsync(stream, 206, "body", 4, ct, "W/" + strong, "bytes 4-7/8"),
                    "wrong-start" => SendAsync(stream, 206, "body", 4, ct, strong, "bytes 3-6/7"),
                    "wrong-end" => SendAsync(stream, 206, "bo", 2, ct, strong, "bytes 4-5/8"),
                    "wrong-total" => SendAsync(stream, 206, "body!", 5, ct, strong, "bytes 4-8/9"),
                    "wrong-length" => SendAsync(stream, 206, "bod", 3, ct, strong, "bytes 4-7/8"),
                    "wrong-unit" => SendAsync(stream, 206, "body", 4, ct, strong, "items 4-7/8"),
                    _ => SendAsync(stream, 206, "body", 4, ct, strong, "bytes 4-7/8")
                };
            }

            var firstTransfer = request.Number == 1 && scenario != "old-part" || request.Path == "/first";
            return firstTransfer
                ? SendAsync(stream, 200, oldBytes[..4], 8, ct, scenario == "weak-initial" ? "W/" + strong : strong)
                : SendAsync(stream, 200, body, 8, ct, strong);
        });

        using var temp = new TemporaryDirectory();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var package = LoopbackPackage(server.Uri("/installer"), 8);
        if (scenario == "checksum")
            package = package with { Files = [package.Files.Single() with
            {
                Checksum = new GogDownloadChecksum(8, Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(body))))
            }] };

        var target = temp.GetPath("setup.sh");
        if (scenario == "old-part")
            await File.WriteAllTextAsync(target + ".part", oldBytes[..4]);
        else
        {
            await Assert.ThrowsAnyAsync<IOException>(() => CreateService(client)
                .DownloadInstallerPackageAsync(package, temp.RootPath));
            Assert.Equal(oldBytes[..4], await File.ReadAllTextAsync(target + ".part"));
            Assert.False(File.Exists(target));
        }

        if (scenario == "edited-part")
            await File.WriteAllTextAsync(target + ".part", "FAKE");
        if (scenario is "old-part" or "edited-part")
        {
            await Assert.ThrowsAsync<GogArchivePublicationDeferred>(() =>
                CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath));
            Assert.Equal(scenario == "old-part" ? oldBytes[..4] : "FAKE", await File.ReadAllTextAsync(target + ".part"));
            Assert.False(File.Exists(target));
            Assert.Equal(scenario == "old-part" ? 0 : 1, server.Requests.Count);
            return;
        }
        if (scenario == "new-url")
            package = package with { Files = [package.Files.Single() with { Url = server.Uri("/new") }] };
        var downloaded = await CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath);
        Assert.Equal(body, await File.ReadAllTextAsync(downloaded.EntryFilePath));
        Assert.False(File.Exists(target + ".part"));
        Assert.False(File.Exists(target + ".part.identity"));
        var ranges = server.Requests.Where(request => request.IsRange).ToArray();
        if (attemptsRange)
        {
            var range = Assert.Single(ranges, request => scenario != "new-redirect" || request.Path == "/other");
            Assert.Equal("bytes=4-", range.Range);
            Assert.Equal(scenario == "checksum" ? null : strong, range.IfRange);
        }
        else
        {
            Assert.Empty(ranges);
        }
        Assert.Equal(scenario is "new-redirect" ? 6 :
            scenario is "checksum" or "same" or "200" or "weak-initial" or "new-url" ? 2 : 3,
            server.Requests.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Loopback_EncodedResumeRequiresAValidFullReplacement(bool providerMd5, bool rejectReplacement)
    {
        const string replacementBytes = "NEW!body";
        const string validator = "\"release-B\"";
        const int offset = 4;
        await using var server = new LoopbackServer(async (request, stream, ct) =>
        {
            if (request.Number == 1)
            {
                await SendAsync(stream, 200, replacementBytes[..offset], replacementBytes.Length, ct, validator);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return;
            }

            if (request.IsRange)
            {
                // Only the encoding makes this otherwise matching resume response unacceptable.
                await SendAsync(stream, 206, replacementBytes[offset..], replacementBytes.Length - offset, ct,
                    validator, $"bytes {offset}-{replacementBytes.Length - 1}/{replacementBytes.Length}",
                    contentEncoding: "gzip");
                return;
            }

            await SendAsync(stream, 200, replacementBytes, replacementBytes.Length, ct, validator,
                contentEncoding: rejectReplacement ? "gzip" : "identity");
        });

        using var temp = new TemporaryDirectory();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var target = temp.GetPath("setup.sh");
        var package = LoopbackPackage(server.Uri("/setup"), replacementBytes.Length);
        if (providerMd5)
        {
            package = package with { Files = [package.Files.Single() with
            {
                Checksum = new GogDownloadChecksum(replacementBytes.Length,
                    Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(replacementBytes))))
            }] };
        }

        using var cancellation = new CancellationTokenSource();
        var cancelAfterPartial = new ProgressSink(progress =>
        {
            if (progress.BytesDownloadedCurrentFile == offset)
                cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService(client)
            .DownloadInstallerPackageAsync(package, temp.RootPath, cancelAfterPartial, cancellation.Token));
        Assert.False(File.Exists(target));
        Assert.Equal(replacementBytes[..offset], await File.ReadAllTextAsync(target + ".part"));
        Assert.Equal(!providerMd5, File.Exists(target + ".part.identity"));

        var progress = new List<GogInstallerDownloadProgress>();
        var resumed = CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath,
            new ProgressSink(progress.Add));
        if (rejectReplacement)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => resumed);
            Assert.Empty(progress);
            Assert.False(File.Exists(target));
        }
        else
        {
            var downloaded = await resumed;
            Assert.Equal(target, downloaded.EntryFilePath);
            Assert.Equal(replacementBytes, await File.ReadAllTextAsync(target));
            Assert.Equal(0L, progress.First().BytesDownloadedCurrentFile);
            Assert.Equal((long)replacementBytes.Length, progress.Last().NetworkBytesOverall);
        }

        Assert.Collection(server.Requests,
            request =>
            {
                Assert.Null(request.Range);
                Assert.Null(request.IfRange);
            },
            request =>
            {
                Assert.Equal($"bytes={offset}-", request.Range);
                Assert.Equal(providerMd5 ? null : validator, request.IfRange);
            },
            request =>
            {
                Assert.Null(request.Range);
                Assert.Null(request.IfRange);
            });
        Assert.False(File.Exists(target + ".part"));
        Assert.False(File.Exists(target + ".part.identity"));
    }

    [Fact]
    public async Task Loopback_GameplayPauseResumesTheSamePartialInstaller()
    {
        const string etag = "\"gameplay-fixture\"";
        await using var server = new LoopbackServer(async (request, stream, ct) =>
        {
            if (request.IsRange)
            {
                await SendAsync(stream, 206, "rest", 4, ct, etag, "bytes 4-7/8");
                return;
            }
            await SendAsync(stream, 200, "part", 8, ct, etag);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        using var temp = new TemporaryDirectory();
        using var client = new HttpClient();
        var service = CreateService(client);
        var package = LoopbackPackage(server.Uri("/game"), 8);
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        var partWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Changed += () =>
        {
            var row = manager.Snapshot().SingleOrDefault();
            if (row.Job?.State == DownloadState.Queued && manager.IsPausedForGameplay)
                paused.TrySetResult();
            if (row.Job?.State == DownloadState.Completed)
                completed.TrySetResult();
        };
        manager.Start(new() { GameplayDownloads = GameplayDownloadMode.PauseForAll }, async (work, ct) =>
        {
            var progress = new ProgressSink(update =>
            {
                work.Progress(new(update.BytesDownloadedOverall, update.BytesTotalOverall));
                if (update.BytesDownloadedOverall == 4)
                    partWritten.TrySetResult();
            });
            await service.DownloadInstallerPackageAsync(package, temp.RootPath, progress, ct);
            return new(DownloadState.Completed);
        });
        try
        {
            Assert.True(manager.Enqueue("gog", DownloadStore.Gog, DownloadKind.Update));
            await partWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (manager.BeginGameplaySession(selected: false))
            {
                await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(server.Requests);
                Assert.Equal(4, Assert.Single(manager.Snapshot()).Progress.Bytes);
                Assert.Equal("part", await File.ReadAllTextAsync(temp.GetPath("setup.sh.part")));
                Assert.True(File.Exists(temp.GetPath("setup.sh.part.identity")));
            }
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var resumed = Assert.Single(server.Requests, request => request.IsRange);
            Assert.Equal("bytes=4-", resumed.Range);
            Assert.Equal(etag, resumed.IfRange);
            Assert.Equal("partrest", await File.ReadAllTextAsync(temp.GetPath("setup.sh")));
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Fact]
    public async Task Loopback_RejectsPartialResponseToFullRequest()
    {
        await using var server = new LoopbackServer((_, stream, ct) =>
            SendAsync(stream, 206, "12345678", 8, ct, range: "bytes 0-7/8"));
        using var temp = new TemporaryDirectory();
        using var client = new HttpClient();
        await Assert.ThrowsAsync<InvalidDataException>(() => CreateService(client)
            .DownloadInstallerPackageAsync(LoopbackPackage(server.Uri("/setup"), 8), temp.RootPath));
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.False(request.IsRange));
        Assert.Empty(Directory.GetFiles(temp.RootPath));
    }

    [Theory]
    [InlineData("headers")]
    [InlineData("partial")]
    [InlineData("checksum")]
    [InlineData("cancel")]
    public async Task Loopback_BlockedReadsReleaseTransferAndPreservePartialBytes(string scenario)
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackServer(async (request, stream, ct) =>
        {
            if (request.Path == "/next")
                await SendAsync(stream, 200, "new!body", 8, ct);
            else
            {
                await SendAsync(stream, 200, scenario == "partial" ? "OLD!" : "", 8, ct, "\"v1\"");
                waiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        });
        using var client = new HttpClient();
        using var temp = new TemporaryDirectory();
        var package = LoopbackPackage(server.Uri("/blocked"), 8, scenario == "checksum" ? server.Uri("/hash") : null);
        var service = CreateService(client, bodyInactivityLimit: TimeSpan.FromMilliseconds(350));
        using var cancellation = new CancellationTokenSource();
        var transfer = service.DownloadInstallerPackageAsync(package, temp.RootPath, ct: cancellation.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
        if (scenario == "cancel")
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer);
        }
        else
            await Assert.ThrowsAsync<GogInstallerInactivityException>(() => transfer.WaitAsync(TimeSpan.FromSeconds(4)));

        if (scenario == "partial")
        {
            Assert.Equal("OLD!", await File.ReadAllTextAsync(temp.GetPath("setup.sh.part")));
            Assert.True(File.Exists(temp.GetPath("setup.sh.part.identity")));
        }
        Assert.False(File.Exists(temp.GetPath("setup.sh")));
        var next = await service.DownloadInstallerPackageAsync(LoopbackPackage(server.Uri("/next"), 8), temp.RootPath);
        Assert.Equal("new!body", await File.ReadAllTextAsync(next.EntryFilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loopback_InactivityBudgetAllowsNetworkProgressAndLocalThrottling(bool rateLimited)
    {
        await using var server = new LoopbackServer(async (_, stream, ct) =>
        {
            await SendAsync(stream, 200, "", 10, ct);
            foreach (var character in "abcdefghij")
            {
                await Task.Delay(rateLimited ? 35 : 75, ct);
                await stream.WriteAsync(new[] { (byte)character }, ct);
            }
        });
        using var client = new HttpClient();
        using var temp = new TemporaryDirectory();
        var service = CreateService(client, bodyInactivityLimit: TimeSpan.FromMilliseconds(450));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await service.DownloadInstallerPackageAsync(LoopbackPackage(server.Uri("/setup"), 10),
            temp.RootPath, null, rateLimited ? new DownloadRateLimiter(5, TimeProvider.System) : null,
            null, CancellationToken.None);
        Assert.Equal("abcdefghij", await File.ReadAllTextAsync(result.EntryFilePath));
        Assert.True(stopwatch.Elapsed > TimeSpan.FromMilliseconds(450));
    }

    [Theory]
    [InlineData(503)]
    [InlineData(403)]
    [InlineData(200)]
    public async Task Loopback_UnavailableOrMalformedChecksumLeavesStagingUntouched(int status)
    {
        const string payload = "verified";
        await using var server = new LoopbackServer((_, stream, ct) => SendAsync(stream, status, "damaged", 7, ct));
        using var client = new HttpClient();
        using var temp = new TemporaryDirectory();
        await File.WriteAllTextAsync(temp.GetPath("setup.sh"), payload);
        var service = CreateService(client);
        var package = LoopbackPackage(server.Uri("/setup"), 8, server.Uri("/hash?private=fixture"));
        var error = await Assert.ThrowsAsync<GogInstallerChecksumException>(() => service
            .DownloadInstallerPackageAsync(package, temp.RootPath));
        Assert.Equal(status == 200, error.IsInvalid);
        Assert.False(GogInstallService.IsLikelyAuthenticationIssue(error));
        Assert.DoesNotContain("private", error.ToString());
        Assert.StartsWith("/hash?", Assert.Single(server.Requests).Path);
        Assert.Equal(payload, await File.ReadAllTextAsync(temp.GetPath("setup.sh")));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Loopback_RejectsSignedLinkWithoutClaimingLoginFailureOrLoggingItsQuery(int status)
    {
        await using var server = new LoopbackServer((_, stream, ct) => SendAsync(stream, status, "", 0, ct));
        using var client = new HttpClient();
        using var temp = new TemporaryDirectory();
        var package = LoopbackPackage(server.Uri("/setup?secret=fixture-signature"), 8);
        var failure = await Assert.ThrowsAsync<GogInstallerLinkRejectedException>(() =>
            CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath));
        Assert.False(GogInstallService.IsLikelyAuthenticationIssue(failure));
        Assert.DoesNotContain("fixture-signature", failure.ToString());
        Assert.Equal("/setup?secret=fixture-signature", Assert.Single(server.Requests).Path);
        Assert.Empty(Directory.GetFiles(temp.RootPath));
    }

    [Fact]
    public async Task Loopback_MultipartSizeConflictCannotProduceAPreparedReceipt()
    {
        await using var server = new LoopbackServer((request, stream, ct) => request.Path == "/setup.sh"
            ? SendAsync(stream, 200, "launch!!", 8, ct)
            : SendAsync(stream, 200, "short", 5, ct));
        using var client = new HttpClient();
        using var temp = new TemporaryDirectory();
        var package = LoopbackPackage(server.Uri("/setup.sh"), 8);
        package = package with { Files = [package.Files.Single(), new(server.Uri("/data.bin"), "data.bin", 8)] };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath));

        Assert.False(File.Exists(temp.GetPath("data.bin")));
        Assert.False(File.Exists(GogInstallerPayload.ReceiptPath(temp.RootPath, GogInstallerArchive.GetRevision(package))));
        Assert.Equal(new[] { "/setup.sh", "/data.bin", "/data.bin" }, server.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task Loopback_ChecksumSizeIsAuthoritativeForLaterCacheChecksAndProgress()
    {
        var hash = Convert.ToHexString(MD5.HashData("launch!!"u8));
        var metadata = $"<file md5=\"{hash}\" total_size=\"8\"/>";
        await using var server = new LoopbackServer((request, stream, ct) => request.Path == "/hash"
            ? SendAsync(stream, 200, metadata, metadata.Length, ct)
            : SendAsync(stream, 200, "launch!!", 8, ct));
        using var client = new HttpClient();
        using var temp = new TemporaryDirectory();
        var package = LoopbackPackage(server.Uri("/setup.sh"), 12, server.Uri("/hash"));
        var progress = new List<GogInstallerDownloadProgress>();
        var service = CreateService(client);
        await service.DownloadInstallerPackageAsync(package, temp.RootPath, new ProgressSink(progress.Add));
        var prepared = await service.DownloadInstallerPackageAsync(package, temp.RootPath, null, null, null,
            CancellationToken.None, requireCachedPayload: true);
        Assert.Equal("launch!!", await File.ReadAllTextAsync(prepared.EntryFilePath));
        Assert.Equal(8, progress.Last().BytesTotalOverall);
        Assert.Equal(8, progress.Last().BytesDownloadedOverall);
        Assert.Single(server.Requests, request => request.Path == "/setup.sh");
    }

    private sealed class ProgressSink(Action<GogInstallerDownloadProgress> report) : IProgress<GogInstallerDownloadProgress>
    {
        public void Report(GogInstallerDownloadProgress value) => report(value);
    }

    [Fact]
    public async Task Loopback_FailedReplacementRetainsThePreviousFinalFile()
    {
        await using var server = new LoopbackServer((_, stream, ct) => SendAsync(stream, 200, "NEW!", 8, ct));
        using var client = new HttpClient();
        using var temp = new TemporaryDirectory();
        await File.WriteAllTextAsync(temp.GetPath("setup.sh"), "OLD!body");
        var package = LoopbackPackage(server.Uri("/setup"), 8);
        await Assert.ThrowsAnyAsync<IOException>(() => CreateService(client).DownloadInstallerPackageAsync(package, temp.RootPath));
        Assert.Equal("OLD!body", await File.ReadAllTextAsync(temp.GetPath("setup.sh")));
    }

    [Fact]
    public async Task Loopback_QueueRecoversFromStallAndReloadedPreparedPayloadRejectsChangedBytes()
    {
        await using var server = new LoopbackServer(async (request, stream, ct) =>
        {
            if (request.Path == "/blocked")
            {
                await SendAsync(stream, 200, "pa", 8, ct);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return;
            }
            await SendAsync(stream, 200, request.Path == "/data.bin" ? "partdata" : "abcdefgh", 8, ct);
        });
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        using var network = new HttpClient();
        using var api = new HttpClient(new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => TokenResponse(),
            "/products/123" => Catalog("/blocked"),
            "/products/456" => Catalog("/setup", "/data"),
            "/blocked" => Link("/blocked"),
            "/setup" => Link("/setup.sh"),
            "/data" => Link("/data.bin"),
            _ => throw new InvalidOperationException("Unexpected API fixture request.")
        }));
        HttpResponseMessage Catalog(params string[] paths) => JsonResponse(System.Text.Json.JsonSerializer.Serialize(new
        {
            downloads = new { installers = new[] { new
            {
                os = "linux", files = paths.Select(path => new { downlink = "https://api.gog.com" + path, size = 8 })
            } } }
        }));
        HttpResponseMessage Link(string path) => JsonResponse(System.Text.Json.JsonSerializer.Serialize(new { downlink = server.Uri(path) }));
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(new SecretKey("retromind:gog", "default"), "fixture");
        var errors = new RecordingErrorService();
        var auth = new GogAuthService(secrets, new GogOAuthClient(api), new GogPkceService(), errors);
        var service = new GogInstallService(auth, api, network, GogInstallService.MaxInstallerFileDownloadBytes,
            GogInstallService.MaxChecksumMetadataBytes, TimeSpan.FromMilliseconds(450));
        var downloads = new GogQueuedDownloadService(service);
        var statePath = temp.GetPath("state", "downloads.json");
        var manager = new DownloadManagerService(statePath, errors, TimeProvider.System);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { KeepGogInstallers = true, GogArchiveDirectory = "Offline" });
        manager.Start(settings, (execution, ct) => downloads.DownloadAsync(execution, execution.Job.StoreGameId!,
            GogInstallPlatform.Linux, null, null, ct, "Fixture"));
        try
        {
            Assert.True(manager.Enqueue("blocked", DownloadStore.Gog, DownloadKind.Update, platform: "linux", storeGameId: "123"));
            Assert.True(manager.Enqueue("followup", DownloadStore.Gog, DownloadKind.Update, platform: "linux", storeGameId: "456"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!manager.Snapshot().Any(row => row.Job.State == DownloadState.InstallationPending))
                await Task.Delay(25, timeout.Token);
            Assert.Equal(DownloadReason.GogNetworkInactivity,
                manager.Snapshot().Single(row => row.Job.ItemId == "blocked").Job.Reason);
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }

        using var queue = new DownloadQueueStore(statePath);
        var prepared = queue.Load().Jobs.Single(job => job.ItemId == "followup");
        Assert.True(prepared.PayloadReady);
        Assert.NotEqual(prepared.Revision, prepared.PayloadRevision);
        var package = (await service.ResolveInstallerPackageAsync("456", GogInstallPlatform.Linux))!;
        var volume = GogArchiveVolume.Validate(settings);
        var destination = await service.ResolveArchiveDestinationAsync(settings, volume, package, null, default);
        var receipt = Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(GogArchiveReceiptEvidence.LocalDownload, receipt.Evidence);
        var fromRestart = CreateService(network);
        var installed = await fromRestart.DownloadInstallerPackageAsync(package, temp.GetPath("install-next"), null,
            null, null, CancellationToken.None, archiveDirectory: destination.FullPath, requireCachedPayload: true,
            preparedPayloadRevision: prepared.PayloadRevision, archiveVolume: volume, registeredArchive: destination);
        Assert.Equal(2, installed.DownloadedFiles.Count);
        var lastArchiveFile = Path.Combine(volume.Root, receipt.SourceDirectory, Path.GetFileName(installed.DownloadedFiles.Last()));
        await File.WriteAllTextAsync(lastArchiveFile, "bad!data");
        await Assert.ThrowsAsync<GogInstallerPayloadUnavailableException>(() => fromRestart.DownloadInstallerPackageAsync(
            package, temp.GetPath("other-install"), null, null, null, CancellationToken.None,
            archiveDirectory: destination.FullPath, requireCachedPayload: true, preparedPayloadRevision: prepared.PayloadRevision,
            archiveVolume: volume, registeredArchive: destination));
        Assert.Equal(3, server.Requests.Count);
    }

    private static GogInstallerPackage LoopbackPackage(string url, long? size, string? checksum = null) =>
        new("123", GogInstallPlatform.Linux, "Fixture", "1.0", [new(url, "setup.sh", size, checksum)]);

    private static async Task SendAsync(NetworkStream stream, int status, string body, int? length, CancellationToken ct,
        string? etag = null, string? range = null, string? location = null, string? contentEncoding = null)
    {
        var headers = $"HTTP/1.1 {status} Fixture\r\nConnection: close\r\n";
        if (length.HasValue)
            headers += $"Content-Length: {length}\r\n";
        if (etag != null)
            headers += $"ETag: {etag}\r\n";
        if (range != null)
            headers += $"Content-Range: {range}\r\n";
        if (location != null)
            headers += $"Location: {location}\r\n";
        if (contentEncoding != null)
            headers += $"Content-Encoding: {contentEncoding}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers + "\r\n" + body), ct);
    }

    private sealed record LoopbackRequest(string Path, string? Range, string? IfRange, int Number)
    {
        public bool IsRange => Range != null;
    }

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly List<Task> _connections = [];
        private int _requests;
        internal System.Collections.Concurrent.ConcurrentQueue<LoopbackRequest> Requests { get; } = new();

        internal LoopbackServer(Func<LoopbackRequest, NetworkStream, CancellationToken, Task> respond)
        {
            _listener.Start();
            _loop = AcceptAsync(respond);
        }

        internal string Uri(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{path}";

        private async Task AcceptAsync(Func<LoopbackRequest, NetworkStream, CancellationToken, Task> respond)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _connections.Add(ServeAsync(connection, respond));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        private async Task ServeAsync(TcpClient connection,
            Func<LoopbackRequest, NetworkStream, CancellationToken, Task> respond)
        {
            using (connection)
            {
                var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var firstLine = await reader.ReadLineAsync(_stop.Token);
                if (firstLine == null)
                    return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
                {
                    var separator = header.IndexOf(':');
                    headers.Add(header[..separator], header[(separator + 1)..].Trim());
                }
                var request = new LoopbackRequest(firstLine.Split(' ')[1], headers.GetValueOrDefault("Range"),
                    headers.GetValueOrDefault("If-Range"), Interlocked.Increment(ref _requests));
                Requests.Enqueue(request);
                await respond(request, stream, _stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _loop;
                await Task.WhenAll(_connections);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally
            {
                _listener.Stop();
                _stop.Dispose();
            }
        }
    }
}
