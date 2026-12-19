using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    private const string RealRtcw = "1598952307";
    private const string CursedSands = "1170735221";
    private const string GermanVoicePack = "1611847231";
    private static readonly (string Id, string Title, string Original)[] RealRtcwProducts =
    [
        (RealRtcw, "RealRTCW", "realrtcw_1.0.sh"),
        (CursedSands, "RealRTCW - Cursed Sands", "realrtcw_cursed_sands_1.0.sh"),
        (GermanVoicePack, "RealRTCW - German Voice Pack", "realrtcw_german_voice_pack_1.0.sh")
    ];
    private static readonly GogOriginalVariant RealRtcwVariant = new(GogInstallPlatform.Linux, "en", "linux-english");

    [Theory]
    [InlineData("success")]
    [InlineData("failed DLC")]
    [InlineData("late approval")]
    [InlineData("revoked")]
    [InlineData("different variant")]
    [InlineData("only DLCs approved")]
    [InlineData("DLC save pending")]
    [InlineData("unproven variants")]
    public async Task PreparedRealRtcwUpdateCapturesDlcApprovalsAndWaitsForEachInstallation(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new RealRtcwResponses(scenario == "failed DLC");
        using var http = new HttpClient(transport);
        var (settings, job, files) = await SeedRealRtcwArchiveAsync(root, http, scenario);
        var store = new GogArchiveManifestStore();
        var volume = GogArchiveVolume.Validate(settings.Downloads);
        var blockDlcSave = scenario == "DLC save pending";

        void ChangeApproval()
        {
            var pending = ReadStoredJob(root);
            Assert.Equal(DownloadState.Installing, pending.State);
            Assert.All(files.Values, path => Assert.True(File.Exists(path)));
            var live = store.ReadOriginalsAsync(settings.Downloads).GetAwaiter().GetResult().Single(set => set.Key.ProductId == GermanVoicePack);
            if (scenario == "late approval")
                store.SaveOriginalsAsync(settings.Downloads, [new(live, GogOriginalDecisionKind.Approved, RealRtcwVariant)]).GetAwaiter().GetResult();
            else if (scenario == "revoked")
                store.SaveOriginalsAsync(settings.Downloads, [new(live, GogOriginalDecisionKind.Revoked)]).GetAwaiter().GetResult();
        }

        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: true, beforeLibrarySave: number =>
        {
            if (number == 1 && scenario is ("late approval" or "revoked"))
                ChangeApproval();
            if (number == 3 && blockDlcSave)
                root.CreateDirectory("retromind_tree.tmp");
        });
        var completed = await desktop.RequestAsync(job, repair: false, viaDownloadManager: true);
        var partial = scenario is "failed DLC" or "DLC save pending";
        Assert.Equal(partial ? DownloadState.RepairRequired : DownloadState.Completed, completed.State);
        Assert.Equal(scenario == "DLC save pending" ? DownloadReason.SavePending :
            partial ? DownloadReason.GogInstallationPartial : DownloadReason.None, completed.Reason);
        Assert.NotNull(desktop.JobAtDialog);
        var savedRequest = desktop.JobAtDialog!;
        Assert.True(DownloadQueueStore.IsValid(savedRequest));
        Assert.Equal(scenario != "only DLCs approved", savedRequest.PreparedOriginals != null);
        Assert.Equal(scenario == "late approval" ? [CursedSands] : new[] { CursedSands, GermanVoicePack }.Order(StringComparer.Ordinal),
            savedRequest.PreparedDlcs!.Scope.Claims.Select(c => c.ProductId).Order(StringComparer.Ordinal));
        var after = await new MediaDataService().LoadAsync();
        var states = Assert.Single(Assert.Single(after).Items).GogDlcInstallations!;
        Assert.Equal("2.0", states.Single(dlc => dlc.ProductId == CursedSands).InstalledVersion);
        Assert.Equal(scenario == "failed DLC", states.Single(dlc => dlc.ProductId == GermanVoicePack).Incomplete);
        Assert.Equal(new[] { RealRtcw, CursedSands, GermanVoicePack }, transport.Downloads.ToArray());
        Assert.Empty(transport.UnexpectedRequests);
        Assert.All(files.Values, path => Assert.True(File.Exists(path)));
        var highlighted = await store.LoadOverviewAsync(settings.Downloads);
        Assert.Equal(3, highlighted.Receipts.Count);
        var successfulDlc = highlighted.Receipts.Single(receipt => receipt.Assignment.ProductId == CursedSands);
        Assert.False(successfulDlc.InstallCleanup?.Completed);
        var pendingCompletions = JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(QueuePath(root)))!;
        Assert.Contains(pendingCompletions.PendingArchiveInstalls!, proof => proof.Published && proof.Archive.ProductId == CursedSands);
        Assert.Equal(GogOriginalCompletion.ReappliedDlc, successfulDlc.OriginalPublication?.Completion);
        var otherDlc = highlighted.Receipts.Single(receipt => receipt.Assignment.ProductId == GermanVoicePack);
        if (scenario is "failed DLC" or "DLC save pending")
        {
            Assert.False(otherDlc.InstallCleanup?.Completed);
            Assert.DoesNotContain(pendingCompletions.PendingArchiveInstalls!, proof => proof.Published && proof.Archive.ProductId == GermanVoicePack);
        }
        if (scenario == "DLC save pending")
            Assert.Equal("1.0", states.Single(dlc => dlc.ProductId == GermanVoicePack).InstalledVersion);

        if (partial)
            Assert.True(desktop.DiscardRemaining(job.Id));
        using var timeout = new CancellationTokenSource(Timeout);
        if (scenario == "DLC save pending")
        {
            var stopped = ReadStoredJob(root);
            Assert.Equal(DownloadState.RepairRequired, stopped.State);
            Assert.Equal(DownloadReason.SavePending, stopped.Reason);
            Assert.True(stopped.GogPlan!.StopAfterCurrent);
            Assert.True(stopped.KeepsPreparedGogSources);
            Assert.All(files.Values, path => Assert.True(File.Exists(path)));
            Assert.False(desktop.CanDecideRecovery(GogInstallDecision.Continue));

            blockDlcSave = false;
            Directory.Delete(root.GetPath("retromind_tree.tmp"));
            Assert.True(desktop.DecideRecovery(GogInstallDecision.Save));
            while (desktop.CurrentJob is not { State: DownloadState.Completed or DownloadState.Cancelled,
                       HasUnconfirmedGogInstallation: false })
                await Task.Delay(20, timeout.Token);
            var saved = Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items);
            Assert.Equal("2.0", saved.GogDlcInstallations!.Single(dlc => dlc.ProductId == GermanVoicePack).InstalledVersion);
        }
        desktop.ResumeQueue();
        var removeOtherDlc = scenario is "success" or "only DLCs approved" or "unproven variants" or "DLC save pending";
        var removeBase = scenario != "only DLCs approved";
        while (true)
        {
            var overview = await store.LoadOverviewAsync(settings.Downloads, timeout.Token);
            if (overview.Receipts.Count == 3 && overview.Receipts.Count(receipt =>
                    HasCompletedOriginalRemoval(overview, receipt, files[receipt.Assignment.ProductId]))
                == 1 + (removeOtherDlc ? 1 : 0) + (removeBase ? 1 : 0))
                break;
            await Task.Delay(20, timeout.Token);
        }
        Assert.Equal(!removeBase, File.Exists(files[RealRtcw]));
        Assert.False(File.Exists(files[CursedSands]));
        Assert.Equal(!removeOtherDlc, File.Exists(files[GermanVoicePack]));
        Assert.All(highlighted.Receipts, receipt => Assert.True(File.Exists(
            Path.Combine(volume.Root, receipt.SourceDirectory, receipt.Files[0].RelativePath))));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task AbandonedOperation_SeparateDlcMenuAfterFamilyAbort(int stopAfter, bool onlyOne)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new RealRtcwResponses(false);
        using var http = new HttpClient(transport);
        var (settings, job, _) = await SeedRealRtcwArchiveAsync(root, http, "success");
        DesktopSession? first = null;
        first = await DesktopSession.StartAsync(root, settings, http, accept: true, clean: true, libraryPublished: number =>
        {
            if (number == stopAfter) Assert.True(first!.DecideRecovery(GogInstallDecision.Abandon));
        });
        DownloadJob stopped;
        await using (first)
        {
            stopped = await first.RequestAsync(job, repair: false, viaDownloadManager: true);
            Assert.Equal(DownloadState.Cancelled, stopped.State);
            Assert.Equal(GogInstallComponentState.Applied, stopped.GogPlan!.Base.State);
        }

        var remaining = stopped.GogPlan!.Dlcs!.Where(part => !part.IsSatisfied).Select(part => part.Product).ToArray();
        Assert.NotEmpty(remaining);
        var chosen = onlyOne ? remaining.Take(1).ToArray() : remaining;
        var store = new GogArchiveManifestStore();
        var prepared = (await store.LoadOverviewAsync(settings.Downloads)).Receipts
            .Where(r => chosen.Contains(r.Assignment.ProductId) && r.InstallCleanup is { IsOpen: true }).ToArray();
        await using (var second = await DesktopSession.StartAsync(root, settings, http, accept: true))
        {
            await second.InstallDlcsFromMenuAsync(chosen);
            Assert.All(chosen, product =>
            {
                var state = Assert.Single(second.Item.GogDlcInstallations!, state => state.ProductId == product);
                Assert.Equal("2.0", state.InstalledVersion);
                Assert.False(state.Incomplete);
            });
            second.ResumeQueue();
            using var timeout = new CancellationTokenSource(Timeout);
            GogArchiveOverview confirmed;
            while (true)
            {
                var overview = await store.LoadOverviewAsync(settings.Downloads);
                if (overview.Manifest.Status == GogArchiveManifestStatus.Ready && overview.CompleteScope &&
                    chosen.All(product => overview.Receipts.Any(r => r.Assignment.ProductId == product)) &&
                    prepared.All(previous => overview.Receipts.Any(r => r.GenerationId == previous.GenerationId)) &&
                    overview.Receipts.Where(r => chosen.Contains(r.Assignment.ProductId)).All(r => r.InstallCleanup is not { IsOpen: true }))
                {
                    confirmed = overview;
                    break;
                }
                if (timeout.IsCancellationRequested)
                {
                    var outstanding = JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(QueuePath(root)))!;
                    Assert.Fail("Unsettled DLC archive operations: " + JsonSerializer.Serialize(overview.Receipts
                        .Where(r => chosen.Contains(r.Assignment.ProductId)).Select(r => new { r.Assignment.ProductId, r.InstallCleanup })) +
                        " pending jobs=" + JsonSerializer.Serialize(outstanding.PendingArchiveJobs) +
                        " pending installs=" + JsonSerializer.Serialize(outstanding.PendingArchiveInstalls));
                }
                await Task.Delay(20);
            }
            foreach (var receipt in prepared)
            {
                var latest = Assert.Single(confirmed.Receipts, r => r.GenerationId == receipt.GenerationId);
                Assert.Equal(receipt.InstallCleanup!.Operation, latest.InstallCleanup!.Operation);
                if (latest.InstallCleanup.SupersededBy != null)
                {
                    Assert.True(latest.InstallCleanup.Abandoned);
                    Assert.False(latest.InstallCleanup.Completed);
                    Assert.True(latest.CleanupAuthorityRetired);
                }
            }
        }
        await using (var restarted = await DesktopSession.StartAsync(root, settings, http, accept: true))
        {
            Assert.All(chosen, product => Assert.Contains(restarted.Item.GogDlcInstallations!, state =>
                state.ProductId == product && state.InstalledVersion == "2.0" && !state.Incomplete));
            Assert.All(remaining.Except(chosen), product => Assert.DoesNotContain(restarted.Item.GogDlcInstallations!, state =>
                state.ProductId == product && state.InstalledVersion == "2.0" && !state.Incomplete));
        }
        Assert.Empty(transport.UnexpectedRequests);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("newer")]
    [InlineData("fail")]
    public async Task AbandonedOperation_FailedFamilyDlcIsSettledOnlyByItsSeparateDurableInstallation(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var marker = root.CreateFile("fail-dlc", "fail");
        using var transport = new RealRtcwResponses(false) { FailureMarker = marker };
        using var http = new HttpClient(transport);
        var (settings, job, originals) = await SeedRealRtcwArchiveAsync(root, http, "success");
        var store = new GogArchiveManifestStore();
        GogArchivePackageReceipt previous;
        await using (var first = await DesktopSession.StartAsync(root, settings, http, accept: true))
        {
            var failed = await first.RequestAsync(job, repair: false, viaDownloadManager: true);
            Assert.Equal(DownloadState.RepairRequired, failed.State);
            Assert.Equal(GogInstallComponentState.Applied, failed.GogPlan!.Base.State);
            Assert.Equal(GogInstallComponentState.Failed, failed.GogPlan.Dlcs!.Single(part => part.Product == GermanVoicePack).State);
            previous = Assert.Single((await store.LoadOverviewAsync(settings.Downloads)).Receipts,
                r => r.Assignment.ProductId == GermanVoicePack);
            Assert.True(previous.InstallCleanup!.IsOpen);
            Assert.True(first.DiscardRemaining(job.Id));
        }
        if (scenario != "fail") File.Delete(marker);
        if (scenario == "newer") transport.SecondDlcVersion = "3.0";
        await using (var later = await DesktopSession.StartAsync(root, settings, http, accept: true))
        {
            await later.InstallDlcsFromMenuAsync(GermanVoicePack);
            var installed = Assert.Single(later.Item.GogDlcInstallations!, state => state.ProductId == GermanVoicePack);
            Assert.Equal(scenario == "fail", installed.Incomplete);
            if (scenario != "fail") Assert.Equal(transport.SecondDlcVersion, installed.InstalledVersion);
            using var timeout = new CancellationTokenSource(Timeout);
            if (scenario == "same")
            {
                later.ResumeQueue();
                while (true)
                {
                    var overview = await store.LoadOverviewAsync(settings.Downloads, timeout.Token);
                    if (overview.CompleteScope && overview.Receipts.SingleOrDefault(r => r.GenerationId == previous.GenerationId) is
                        { InstallCleanup: { Abandoned: true, SupersededBy: not null } retired } current)
                    {
                        Assert.False(retired.Completed);
                        Assert.Equal(previous.InstallCleanup!.Operation, retired.Operation);
                        Assert.True(current.CleanupAuthorityRetired);
                        Assert.True(current.OriginalPublication?.CleanupAuthorityRetired);
                        break;
                    }
                    await Task.Delay(20, timeout.Token);
                }
                Assert.True(File.Exists(originals[GermanVoicePack]));
            }
            else
            {
                var current = Assert.Single((await store.LoadOverviewAsync(settings.Downloads)).Receipts,
                    r => r.GenerationId == previous.GenerationId);
                Assert.True(current.InstallCleanup!.IsOpen);
                if (scenario == "newer")
                {
                    var overview = await store.LoadOverviewAsync(settings.Downloads);
                    Assert.Contains(overview.Receipts, r => r.Assignment.ProductId == GermanVoicePack &&
                        r.VersionLabel == "3.0" && r.GenerationId != previous.GenerationId);
                }
            }
        }
        await using (var restarted = await DesktopSession.StartAsync(root, settings, http, accept: true))
        {
            var installed = Assert.Single(restarted.Item.GogDlcInstallations!, state => state.ProductId == GermanVoicePack);
            Assert.Equal(scenario == "fail", installed.Incomplete);
        }
        Assert.Empty(transport.UnexpectedRequests);
    }

    private static async Task<(AppSettings Settings, DownloadJob Job, Dictionary<string, string> Originals)> SeedRealRtcwArchiveAsync(
        TemporaryDirectory root, HttpClient http, string scenario, bool direct = false)
    {
        var installed = RealRtcwProducts.Skip(1).Select(product => new GogDlcInstallationState
        {
            ProductId = product.Id, Title = product.Title, Platform = "linux", InstalledVersion = "1.0"
        }).ToList();
        var (settings, job, _) = await SeedAsync(root, http, direct ? "staged-archive-update" : "registered-archive-update", false, false,
            RealRtcw, "RealRTCW", installed, allowCleanupAtEnqueue: true);
        var store = new GogArchiveManifestStore();
        var initial = await store.LoadOverviewAsync(settings.Downloads);
        var prepared = initial.Receipts.SingleOrDefault();
        var folder = prepared?.Assignment.RelativePath ?? "RealRTCW";
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, title, filename) in RealRtcwProducts)
        {
            files.Add(id, root.CreateFile(Path.Combine("Offline", folder, filename), "old installer for " + id));
            var original = new GogArchiveInstallerReference(folder, filename);
            var assignment = new GogArchiveAssignment(id, title, folder, id == RealRtcw ? null : RealRtcw,
                InstallerSets: id == RealRtcw && prepared != null ? [original, new(prepared.SourceDirectory, prepared.Files[0].RelativePath)] : [original]);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await store.SaveAsync(settings.Downloads,
                await store.LoadAsync(settings.Downloads), assignment)).Status);
        }
        Assert.Empty((await store.LoadOverviewAsync(settings.Downloads)).Issues);
        var sets = await store.ReadOriginalsAsync(settings.Downloads);
        Assert.Equal(3, sets.Count);
        Assert.All(sets, set => Assert.False(set.Protected));
        var variant = scenario == "unproven variants" ? new(GogInstallPlatform.Linux, null, null) : RealRtcwVariant;
        await store.SaveOriginalsAsync(settings.Downloads, sets.Where(set =>
            !(scenario == "late approval" && set.Key.ProductId == GermanVoicePack) &&
            !(scenario == "only DLCs approved" && set.Key.ProductId == RealRtcw))
            .Select(set => new GogOriginalSelection(set, GogOriginalDecisionKind.Approved,
                scenario == "different variant" && set.Key.ProductId == GermanVoicePack
                    ? variant with { Group = "another-group" } : variant)).ToArray());

        if (!direct)
        {
            settings.Downloads = settings.Downloads with { LimitToTimeWindow = false };
            using (var queue = new DownloadQueueStore(QueuePath(root)))
            {
                queue.Load();
                queue.Save([job with { State = DownloadState.Queued, Reason = DownloadReason.None }]);
            }
            await using (var desktop = await DesktopSession.StartAsync(root, settings, http, accept: false))
                job = await WaitForFamilyAsync(desktop);
            Assert.Equal(DownloadState.InstallationPending, job.State);
            Assert.True(job.GogPlan?.IsReady);
            using (var queue = new DownloadQueueStore(QueuePath(root)))
            {
                var existing = queue.Load();
                queue.Save(existing.Jobs, isPaused: true, existing.PendingArchiveJobs, existing.PendingArchiveInstalls,
                    existing.PendingItchCleanup, existing.PendingGogStaging);
            }
        }
        return (settings, job, files);
    }

    private sealed class RealRtcwResponses(bool failDlc) : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Downloads { get; } = new();
        internal ConcurrentQueue<Uri> UnexpectedRequests { get; } = new();
        internal Func<Task>? BeforeDlcCatalog { get; set; }
        internal Action? BeforeSecondDlcPayload { get; set; }
        internal string? FailureMarker { get; init; }
        internal string SecondDlcVersion { get; set; } = "2.0";
        private int _catalogCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (uri.Host == "auth.gog.com" && uri.AbsolutePath == "/token")
                return Json("""{"access_token":"fixture","refresh_token":"fixture","user_id":"fixture","expires_in":3600}""");
            if (uri.Host == "embed.gog.com")
            {
                if (uri.AbsolutePath == "/user/data/games")
                    return Json(JsonSerializer.Serialize(new { owned = RealRtcwProducts.Select(product => long.Parse(product.Id)) }));
                if (uri.AbsolutePath.StartsWith("/account/gameDetails/", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (uri.Host == "api.gog.com" && segments is ["products", var productId] &&
                RealRtcwProducts.Any(p => p.Id == productId))
            {
                var node = Product(productId);
                if (productId == RealRtcw && uri.Query.Contains("expanded_dlcs", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref _catalogCalls) == 1 && BeforeDlcCatalog != null)
                        await BeforeDlcCatalog();
                    node["expanded_dlcs"] = new System.Text.Json.Nodes.JsonArray(Product(CursedSands), Product(GermanVoicePack));
                }
                return Json(node.ToJsonString());
            }
            if (uri.Host == "api.gog.com" && segments is ["installer", var id])
                return Json($$"""{"downlink":"https://cdn.invalid/{{id}}/setup.sh","checksum":"https://cdn.invalid/{{id}}/checksum.xml"}""");
            if (uri.Host == "cdn.invalid" && segments is [var contentId, var name])
            {
                var content = Payload(contentId);
                if (name == "checksum.xml")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                        $"""<file total_size="{content.Length}" md5="{Convert.ToHexString(MD5.HashData(content))}" />""",
                        Encoding.UTF8, "application/xml") };
                if (name == "setup.sh")
                {
                    if (contentId == GermanVoicePack)
                        BeforeSecondDlcPayload?.Invoke();
                    Downloads.Enqueue(contentId);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
                }
            }
            ct.ThrowIfCancellationRequested();
            UnexpectedRequests.Enqueue(uri);
            throw new InvalidOperationException($"Unexpected GOG fixture request: {uri}.");
        }

        private System.Text.Json.Nodes.JsonObject Product(string id)
        {
            var product = RealRtcwProducts.Single(product => product.Id == id);
            var data = new
            {
                id, title = product.Title,
                base_product = id == RealRtcw ? null : new { id = RealRtcw },
                downloads = new { installers = new[] { new
                {
                    id = RealRtcwVariant.Group, os = "linux", language = "en", version = id == GermanVoicePack ? SecondDlcVersion : "2.0",
                    files = new[] { new { size = Payload(id).Length, downlink = "https://api.gog.com/installer/" + id } }
                } } }
            };
            return JsonSerializer.SerializeToNode(data)!.AsObject();
        }

        private byte[] Payload(string id) => Encoding.UTF8.GetBytes($$"""
            #!/bin/sh
            {{(id == GermanVoicePack && FailureMarker != null ? "[ ! -f '" + FailureMarker + "' ] || exit 17" :
                failDlc && id == GermanVoicePack ? "exit 17" : "")}}
            destination=
            while [ "$#" -gt 0 ]; do
                if [ "$1" = "--destination" ]; then
                    shift
                    destination="$1"
                fi
                shift
            done
            [ -d "$destination" ] || exit 9
            {{(id == RealRtcw ? """
            printf '#!/bin/sh\nexit 0\n' > "$destination/start.sh"
            chmod +x "$destination/start.sh"
            """ : $"printf 'new DLC payload' > \"$destination/dlc-{id}.bin\"")}}
            """);

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
