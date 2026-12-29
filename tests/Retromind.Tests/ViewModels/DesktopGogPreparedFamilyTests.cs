using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    private const string FamilyTitle = "Wartales";
    private const string FamilyGame = "123";
    private static readonly (string Id, string Title)[] FamilyDlcs =
        [("501", "The Tavern Opens!"), ("502", "The Pits"), ("503", "The Skelmar Invasion")];

    [Theory]
    [InlineData("install")]
    [InlineData("clean")]
    [InlineData("local-proof")]
    [InlineData("offline-resume")]
    [InlineData("changed-resume")]
    [InlineData("missing")]
    [InlineData("modified")]
    [InlineData("scope")]
    [InlineData("installer-failed")]
    [InlineData("recover-local")]
    [InlineData("recover-restart")]
    [InlineData("recover-clean")]
    [InlineData("recover-redownload")]
    [InlineData("recover-offer")]
    [InlineData("recover-transfer")]
    [InlineData("recover-skip")]
    [InlineData("recover-dependent")]
    [InlineData("recover-abort")]
    [InlineData("recover-repeat")]
    [InlineData("recover-base")]
    [InlineData("recover-save")]
    [InlineData("recover-save-restart")]
    [InlineData("recover-uncertain")]
    [InlineData("recover-stop-active")]
    [InlineData("recover-source-missing")]
    [InlineData("recover-two-failures")]
    [InlineData("recover-decision")]
    [InlineData("recover-unknown")]
    public Task PreparedGogFamilyReusesLocalPackagesAndRunsInANewOfflineProcess(string scenario) =>
        RunFamilyScenarioAsync(scenario);

    [Theory]
    [InlineData("dialog-unchanged")]
    [InlineData("dialog-dlc")]
    [InlineData("dialog-stored-path")]
    [InlineData("dialog-chosen-path")]
    [InlineData("dialog-retained-clean")]
    [InlineData("dialog-revision")]
    [InlineData("dialog-mode-denied")]
    [InlineData("dialog-start-denied")]
    public Task PreparationComparisonChecksTheConfirmedFamilyBeforeExecution(string scenario) =>
        RunFamilyScenarioAsync(scenario);

    private async Task RunFamilyScenarioAsync(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new FamilyResponses(scenario == "installer-failed");
        transport.LocalProof = scenario == "local-proof" ? "503" : null;
        using var http = new HttpClient(transport);
        var (settings, job, _) = await SeedAsync(root, http, "gog-family", repair: true, archive: false,
            FamilyGame, FamilyTitle, FamilyDlcs.Select(dlc => new GogDlcInstallationState
            { ProductId = dlc.Id, Title = dlc.Title, Platform = "linux", InstalledVersion = "1.0" }).ToList());
        settings.Downloads = GogArchiveVolume.Confirm(settings.Downloads with
        {
            GogArchiveDirectory = "Offline", LimitToTimeWindow = false
        });
        root.CreateDirectory("Offline", FamilyTitle);
        var archive = new GogArchiveManifestStore();
        foreach (var (id, title) in FamilyDlcs.Prepend((FamilyGame, FamilyTitle)))
        {
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await archive.SaveAsync(settings.Downloads,
                await archive.LoadAsync(settings.Downloads),
                new(id, title, FamilyTitle, id == FamilyGame ? null : FamilyGame))).Status);
        }

        using (var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService()))
        {
            var downloader = provider.GetRequiredService<GogQueuedDownloadService>();
            var archived = job with { Id = Guid.NewGuid(), Kind = DownloadKind.OfflineInstaller, StoreGameId = "501", Revision = "" };
            Assert.Equal(DownloadState.Completed, (await downloader.DownloadAsync(
                new(archived, settings.Downloads, false, _ => { }, () => false, QueueManagesGogStaging: true),
                "501", GogInstallPlatform.Linux, null, null, default, FamilyTitle)).State);
            var staged = job with { Id = Guid.NewGuid(), StoreGameId = "502", Revision = "" };
            Assert.NotNull((await downloader.DownloadAsync(
                new(staged, settings.Downloads, false, _ => { }, () => false, QueueManagesGogStaging: true),
                "502", GogInstallPlatform.Linux, null, null, default, FamilyTitle)).GogPlan?.Base.Staging);
        }
        transport.Downloads.Clear();
        Interlocked.Exchange(ref transport.Requests, 0);
        var interrupted = scenario is "offline-resume" or "changed-resume";
        if (interrupted)
            transport.Unavailable = "503";
        using (var queue = new DownloadQueueStore(QueuePath(root)))
        {
            queue.Load();
            queue.Save([job with { State = DownloadState.Queued, Reason = DownloadReason.None }]);
        }

        DownloadJob prepared;
        await using (var desktop = await DesktopSession.StartAsync(root, settings, http, accept: false))
        {
            prepared = await WaitForFamilyAsync(desktop);
            if (interrupted)
            {
                Assert.Equal(DownloadReason.NetworkFailure, prepared.Reason);
                Assert.Equal(1, prepared.GogPlan!.Dlcs!.Count(part => part.State == GogInstallComponentState.Pending));
            }
        }
        var previousRevision = prepared.GogPlan!.Dlcs!.Single(x => x.Product == "502").Revision;
        if (interrupted)
        {
            transport.Unavailable = null;
            if (scenario == "changed-resume")
                transport.Changed = "502";
            await using var reopened = await DesktopSession.StartAsync(root, settings, http, accept: false);
            Assert.True(reopened.RetryJob(job.Id));
            prepared = await WaitForFamilyAsync(reopened);
        }
        Assert.Equal(DownloadState.InstallationPending, prepared.State);
        Assert.Equal(scenario == "changed-resume" ? new[] { FamilyGame, "502", "503" } :
            new[] { FamilyGame, "503" }, transport.Downloads.ToArray());
        Assert.True(prepared.GogPlan!.IsReady);
        Assert.Equal(4, prepared.GogPlan.Components.Count());
        Assert.NotNull(prepared.GogPlan.Dlcs!.Single(x => x.Product == "501").Archive);
        Assert.NotNull(prepared.GogPlan.Dlcs!.Single(x => x.Product == "502").Staging);
        Assert.Equal(scenario != "changed-resume", previousRevision == prepared.GogPlan.Dlcs!.Single(x => x.Product == "502").Revision);
        Console.WriteLine($"E7b.3 family {scenario} preparation HTTP={transport.Requests} downloads={string.Join(",", transport.Downloads)}");
        var queuedJson = File.ReadAllText(QueuePath(root));
        Assert.DoesNotContain("cdn.invalid", queuedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixture-refresh", queuedJson, StringComparison.OrdinalIgnoreCase);
        if (scenario is "missing" or "modified")
        {
            var part = prepared.GogPlan.Dlcs!.Single(dlc => dlc.Product == "503");
            using var source = GogPreparedInstallSource.OpenStaging(part);
            var file = source.Files.EntryFilePath;
            if (scenario == "missing")
                File.Delete(file);
            else
            {
                var previous = File.GetLastWriteTimeUtc(file);
                var bytes = File.ReadAllBytes(file);
                bytes[^2] ^= 1;
                File.WriteAllBytes(file, bytes);
                File.SetLastWriteTimeUtc(file, previous);
            }
        }
        if (scenario == "dialog-retained-clean")
        {
            using var queue = new DownloadQueueStore(QueuePath(root));
            var current = Assert.Single(queue.Load().Jobs);
            var plan = current.GogPlan!;
            var retained = plan.Dlcs!.Single(part => part.Product == "501") with
            {
                State = GogInstallComponentState.Retained, Archive = null
            };
            queue.Save([current with { GogPlan = plan.WithComponent(retained) }]);
        }
        root.CreateFile("family-settings.json", JsonSerializer.Serialize(settings));
        if (scenario.StartsWith("recover-", StringComparison.Ordinal))
        {
            using (var queue = new DownloadQueueStore(QueuePath(root)))
            {
                var existing = queue.Load();
                var plan = prepared.GogPlan!;
                var last = plan.Dlcs!.Single(part => part.Product == "503");
                queue.Save([Assert.Single(existing.Jobs) with { GogPlan = plan.WithComponent(last with
                { Requires = scenario == "recover-dependent" ? ["502"] : scenario == "recover-unknown" ? null : [] }) }]);
            }
            root.CreateFile("fail-" + (scenario == "recover-base" ? FamilyGame : "502"), "");
            if (scenario is "recover-uncertain" or "recover-stop-active")
                root.CreateFile("hold-502", "");
            if (scenario == "recover-two-failures")
                root.CreateFile("fail-501", "");
            if (scenario is "recover-local" or "recover-save" or "recover-stop-active")
            {
                await RunFamilyChildAsync(root, scenario == "recover-local" ? "recover-same-process" : scenario);
                return;
            }
            await RunFamilyChildAsync(root, scenario == "recover-clean" ? "recover-initial-clean" :
                scenario == "recover-base" ? "recover-initial-base" :
                scenario == "recover-dependent" ? "recover-initial-dependent" :
                scenario == "recover-two-failures" ? "recover-initial-first-dlc" :
                scenario == "recover-save-restart" ? "recover-initial-save-crash" :
                scenario == "recover-uncertain" ? "recover-initial-crash" : "recover-initial");
            if (scenario == "recover-source-missing")
            {
                using var queue = new DownloadQueueStore(QueuePath(root));
                var part = Assert.Single(queue.Load().Jobs).GogPlan!.Dlcs!.Single(component => component.Product == "502");
                using var source = GogPreparedInstallSource.OpenStaging(part);
                File.Delete(source.Files.EntryFilePath);
            }
            if (scenario == "recover-redownload")
            {
                await RunFamilyChildAsync(root, "recover-redownload");
                scenario = "recover-restart";
            }
            if (scenario == "recover-decision")
            {
                await RunFamilyChildAsync(root, "recover-saved-decision-crash");
                scenario = "recover-after-decision";
            }
            if (scenario == "recover-unknown")
            {
                await RunFamilyChildAsync(root, "recover-unknown-approval-crash");
                scenario = "recover-unknown-resume";
            }
            await RunFamilyChildAsync(root, scenario);
            if (scenario is "recover-skip" or "recover-abort" or "recover-dependent")
                await RunFamilyChildAsync(root, "recover-history-" + scenario["recover-".Length..]);
            return;
        }
        await RunFamilyChildAsync(root, scenario);
    }

    private async Task RunFamilyChildAsync(TemporaryDirectory root, string scenario)
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { GetType().Assembly.Location, "--gog-prepared-family-probe", root.RootPath, scenario })
            info.ArgumentList.Add(arg);
        using var childProcess = Process.Start(info)!;
        var stdout = childProcess.StandardOutput.ReadToEndAsync();
        var stderr = childProcess.StandardError.ReadToEndAsync();
        if (scenario == "recover-initial-crash")
        {
            try
            {
                await WaitForFileAsync(root.GetPath("running-502"));
                Assert.False(childProcess.HasExited);
            }
            finally
            {
                if (!childProcess.HasExited)
                    childProcess.Kill(entireProcessTree: true);
                await childProcess.WaitForExitAsync().WaitAsync(Timeout);
            }
            Assert.NotEqual(0, childProcess.ExitCode);
            return;
        }
        try { await childProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(35)); }
        finally { if (!childProcess.HasExited) { childProcess.Kill(entireProcessTree: true); await childProcess.WaitForExitAsync(); } }
        if (scenario == "recover-initial-save-crash")
            Assert.Equal(72, childProcess.ExitCode);
        else if (scenario is "recover-saved-decision-crash" or "recover-unknown-approval-crash")
            Assert.Equal(73, childProcess.ExitCode);
        else
            Assert.True(childProcess.ExitCode == 0, (await stdout) + (await stderr));
        Console.WriteLine(await stdout);
    }

    private static async Task<DownloadJob> WaitForFamilyAsync(DesktopSession desktop)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (desktop.CurrentJob.State is not (DownloadState.InstallationPending or DownloadState.Failed))
            await Task.Delay(20, timeout.Token);
        return desktop.CurrentJob;
    }

    internal static async Task<int> RunPreparedFamilyProbeAsync(string path, string scenario)
    {
        var root = new TemporaryDirectory(path);
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(root.GetPath("family-settings.json")))!;
        if (scenario.StartsWith("recover-", StringComparison.Ordinal))
            return await RunFamilyRecoveryProbeAsync(root, settings, scenario);
        using var denied = new DeniedFamilyRequests();
        using var http = new HttpClient(denied);
        AvaloniaTestDispatcher.EnsureStarted();
        if (scenario.StartsWith("dialog-", StringComparison.Ordinal))
            return await CheckFamilyConfirmationAsync(root, settings, http, denied, scenario);
        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: true, authenticated: false,
            clean: scenario is "clean" or "missing" or "modified");
        var sourcePaths = new List<string>();
        if (scenario is not ("missing" or "modified" or "scope"))
        {
            var archive = new GogArchiveManifestStore();
            foreach (var component in desktop.CurrentJob.GogPlan!.Components)
            {
                using var source = component.Archive == null ? GogPreparedInstallSource.OpenStaging(component) :
                    archive.OpenPreparedArchive(settings.Downloads, component, default);
                sourcePaths.AddRange(source.Files.DownloadedFiles);
            }
        }
        using var monitor = sourcePaths.Count == 0 ? null : new GogArchiveManifestTests.OpenMonitor(sourcePaths);
        if (scenario == "scope")
            await UiThreadHelper.InvokeAsync(() => desktop.Item.GogDlcInstallations!.RemoveAt(0));
        var outcome = await desktop.RequestAsync(desktop.CurrentJob, repair: false, viaDownloadManager: true);
        Assert.Equal(0, denied.Count);
        var target = desktop.Item.CustomFields[CustomFieldKeyHelper.StoreInstallPath];
        Assert.True(GogInstallPathHelper.TryResolveStoredPath(target, out var install));
        if (scenario is "missing" or "modified" or "scope")
        {
            Assert.Equal(scenario == "scope" ? DownloadState.InstallationPending : DownloadState.Failed, outcome.State);
            Assert.Equal(scenario == "scope" ? DownloadReason.GogPreparedScopeChanged : DownloadReason.GogPreparedSourceUnavailable,
                outcome.Reason);
            Assert.True(outcome.PayloadReady);
            Assert.Equal(scenario == "scope" ? [] : [DownloadState.Installing], desktop.StatesAtDialog);
            Assert.Equal("old launch file", File.ReadAllText(Path.Combine(install, "start.sh")));
            Assert.False(File.Exists(Path.Combine(install, "started-123")));
        }
        else
        {
            Assert.True(outcome.State == (scenario == "installer-failed" ? DownloadState.RepairRequired : DownloadState.Completed),
                $"{scenario} ended in {outcome.State}/{outcome.Reason}. {string.Join(" ", desktop.UnexpectedWindows)}\n{desktop.LastProcessLog?.LogText}");
            Assert.Equal(GogInstallComponentState.Applied, outcome.GogPlan!.Base.State);
            Assert.Equal(scenario == "clean", outcome.GogPlan.Clean);
            Assert.Equal(scenario == "installer-failed", outcome.GogPlan.Dlcs!.Any(dlc => dlc.State == GogInstallComponentState.Failed));
            Assert.All(FamilyDlcs, dlc => Assert.True(File.Exists(Path.Combine(install, "started-" + dlc.Id))));
            if (scenario == "local-proof")
            {
                var saved = Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items);
                var added = saved.GogDlcInstallations!.Single(dlc => dlc.ProductId == "503");
                Assert.Null(added.InstalledProviderSignature);
                Assert.Equal(outcome.GogPlan.Dlcs!.Single(dlc => dlc.Product == "503").Completion,
                    StoreInstallationReceipt.ReadDlc(saved, added)?.Receipt);
                Assert.False(StoreInstallationReceipt.ReadDlc(saved, added)!.CanMatchUpdateRevision);
            }
        }
        Console.WriteLine($"E7b.3 family {scenario} state={outcome.State} components={outcome.GogPlan!.Components.Count()} " +
            $"GOG calls={denied.Count} installer-opens={monitor?.CountOpens().Values.Sum()}");
        return 0;
    }

    private static async Task<int> CheckFamilyConfirmationAsync(TemporaryDirectory root, AppSettings settings,
        HttpClient http, DeniedFamilyRequests denied, string scenario)
    {
        using var calls = new EnvironmentVariableScope(("RETROMIND_TEST_GOG_FAILURES", root.RootPath));
        var clean = scenario is "dialog-retained-clean" or "dialog-mode-denied";
        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: true,
            authenticated: false, clean: clean);
        var job = desktop.CurrentJob;
        var plan = job.GogPlan!;
        Assert.True(plan is { Version: 2, IsReady: true } && plan.IsValidFor(job));
        var item = desktop.Item;
        var stored = item.CustomFields[CustomFieldKeyHelper.StoreInstallPath];
        Assert.True(GogInstallPathHelper.TryResolveStoredPath(stored, out var install));
        var other = root.GetPath("other");
        var files = Snapshot();
        GogInstallDialogViewModel? dialog = null;
        desktop.DialogOpened = vm =>
        {
            dialog = vm;
            var current = DesktopGogWorkflow.CaptureGogInstallScope(item);
            Assert.Equal((plan.Scope, plan.Target), (current.Identity, current.Target));
            Assert.Equal(install, vm.InstallPath);
            Assert.False(vm.ShowDlcReinstallSelection);
            if (scenario == "dialog-dlc")
                item.GogDlcInstallations!.RemoveAt(0);
            if (scenario == "dialog-stored-path")
                item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = Path.Combine(stored, ".");
            if (scenario == "dialog-chosen-path")
                vm.InstallPath = other;
        };
        if (scenario is "dialog-revision" or "dialog-mode-denied" or "dialog-start-denied")
        {
            var steps = new List<string>();
            var revision = scenario == "dialog-revision";
            var execution = new DownloadExecution(job with
            {
                InstallRequested = true, Revision = revision ? new string('A', 64) : job.Revision
            }, settings.Downloads, true, _ => { }, () => throw new InvalidOperationException(),
                BeginPreparedGogInstallation: _ => { steps.Add("begin"); return true; },
                ConfirmGogInstallMode: (_, _) => { steps.Add("mode"); return scenario != "dialog-mode-denied"; },
                CheckpointGogComponent: (product, state, _, _, _, _) => { steps.Add($"{product}:{state}"); return false; });
            var outcome = await desktop.ExecuteAsync(execution);
            Assert.Equal(revision ? (DownloadState.Queued, DownloadReason.GogPayloadChanged, false, true) :
                (DownloadState.InstallationPending, DownloadReason.ManualGogInstallation, true, false),
                (outcome.State, outcome.Reason, outcome.PayloadReady, outcome.RedownloadRequired));
            Assert.Equal(scenario switch
            {
                "dialog-revision" => ["begin"],
                "dialog-mode-denied" => ["begin", "mode"],
                _ => new[] { "begin", "mode", "123:Started" }
            }, steps);
            Assert.Equal(scenario == "dialog-start-denied", desktop.LastProcessLog != null);
        }
        else
        {
            var outcome = await desktop.RequestAsync(job, repair: false, viaDownloadManager: true);
            Assert.Equal([DownloadState.Installing], desktop.StatesAtDialog);
            Assert.Equal(scenario == "dialog-unchanged" ? (DownloadState.Completed, DownloadReason.None, true) :
                (DownloadState.InstallationPending, DownloadReason.GogPreparedScopeChanged, true),
                (outcome.State, outcome.Reason, outcome.PayloadReady));
        }
        Assert.Single(desktop.StatesAtDialog);
        Assert.Equal(0, desktop.CleanConfirmations);
        Assert.NotNull(dialog?.Result);
        Assert.Equal(scenario == "dialog-chosen-path" ? other : install, dialog.Result.InstallPath);
        Assert.Equal(clean, dialog.Result.CleanInstall);
        Assert.Equal(["502", "503", "501"], dialog.Result.DlcProductIdsToReinstall);
        Assert.Equal(0, denied.Count);
        var starts = root.GetPath("installer-calls");
        if (scenario == "dialog-unchanged")
            Assert.Equal(["123", "501", "502", "503"], File.ReadAllLines(starts));
        else
        {
            Assert.False(File.Exists(starts));
            Assert.False(Directory.Exists(other));
            Assert.Equal(files, Snapshot());
        }
        return 0;

        string[] Snapshot() => Directory.EnumerateFiles(install, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(path => path + ":" + File.ReadAllText(path)).ToArray();
    }

    private sealed class DeniedFamilyRequests : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            throw new HttpRequestException("GOG is unavailable in the new process.");
        }
    }

    private sealed class FamilyResponses(bool failInstaller) : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Downloads { get; } = new();
        internal string? Unavailable { get; set; }
        internal string? Changed { get; set; }
        internal string? LocalProof { get; set; }
        internal bool LocalArchiveFixture { get; init; }
        internal int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            if (uri.Host == "auth.gog.com")
                return Json("""{"access_token":"fixture","refresh_token":"fixture-refresh","user_id":"fixture","expires_in":3600}""");
            if (parts is ["products", var id])
            {
                var title = id == FamilyGame ? FamilyTitle : FamilyDlcs.Single(dlc => dlc.Id == id).Title;
                var payload = Script(id);
                return Json(JsonSerializer.Serialize(new
                {
                    id, title, base_product = id != FamilyGame ? new { id = FamilyGame } : null,
                    downloads = new { installers = new[] { new
                    {
                        id = "linux-english", os = "linux", language = "en",
                        version = LocalArchiveFixture && Changed != id ? "1.0" : "2.0",
                        files = new[] { new { size = payload.Length, downlink = "https://api.gog.com/link/" + id } }
                    } } }
                }));
            }
            if (parts is ["link", var product])
                return product == LocalProof ? Json($$"""{"downlink":"https://cdn.invalid/{{product}}/setup.sh"}""") :
                    Json($$"""{"downlink":"https://cdn.invalid/{{product}}/setup.sh","checksum":"https://cdn.invalid/{{product}}/hash"}""");
            if (parts is [var content, "hash"])
            {
                var payload = Script(content);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    $"""<file total_size="{payload.Length}" md5="{Convert.ToHexString(MD5.HashData(payload))}" />""") });
            }
            if (parts is [var download, "setup.sh"])
            {
                if (Unavailable == download)
                    throw new HttpRequestException("Synthetic connection loss.");
                Downloads.Enqueue(download);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Script(download)) });
            }
            throw new InvalidOperationException(uri.AbsolutePath);
        }

        private byte[] Script(string id) => Encoding.UTF8.GetBytes($$"""
            #!/bin/sh
            # Revision {{(Changed == id ? "B" : "A")}}
            set -eu
            while [ "$#" -gt 0 ]; do
                if [ "$1" = --destination ]; then
                    touch "$2/started-{{id}}"
                    if [ -n "${RETROMIND_TEST_GOG_FAILURES:-}" ]; then
                        printf '%s\n' '{{id}}' >> "$RETROMIND_TEST_GOG_FAILURES/installer-calls"
                        if [ -f "$RETROMIND_TEST_GOG_FAILURES/hold-{{id}}" ]; then
                            touch "$RETROMIND_TEST_GOG_FAILURES/running-{{id}}"
                            while [ -f "$RETROMIND_TEST_GOG_FAILURES/hold-{{id}}" ]; do
                                if [ -f "$RETROMIND_TEST_GOG_FAILURES/interrupt-{{id}}" ]; then
                                    touch "$RETROMIND_TEST_GOG_FAILURES/interrupted-{{id}}"
                                    exit 17
                                fi
                                sleep 0.02
                            done
                        fi
                    fi
                    if [ -f "${RETROMIND_TEST_GOG_FAILURES:-/dev/null}/fail-{{id}}" ]; then exit 17; fi
                    {{(LocalArchiveFixture && id == "501" ? """if [ -f "$RETROMIND_TEST_GOG_FAILURES/fail-save-501" ]; then mkdir "$RETROMIND_TEST_GOG_FAILURES/retromind_tree.tmp"; fi""" : "")}}
                    {{(LocalArchiveFixture ? $"printf '%s\\n' '{id}:{(Changed == id ? "new" : "old")}' >> \"$RETROMIND_TEST_GOG_FAILURES/installer-generations\"" : "")}}
                    {{(id == FamilyGame ? """printf '#!/bin/sh\nexit 0\n' > "$2/start.sh"; chmod +x "$2/start.sh" """ : "")}}
                    exit {{(failInstaller && id == "503" ? "17" : "0")}}
                fi
                shift
            done
            exit 9
            """);

        private static Task<HttpResponseMessage> Json(string body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
