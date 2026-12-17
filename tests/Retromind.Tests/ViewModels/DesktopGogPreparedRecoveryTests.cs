using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    private static async Task<int> RunFamilyRecoveryProbeAsync(TemporaryDirectory root, AppSettings settings, string scenario)
    {
        var online = scenario is "recover-redownload" or "recover-transfer" or "recover-offer";
        using var failures = new EnvironmentVariableScope(("RETROMIND_TEST_GOG_FAILURES", root.RootPath));
        using var denied = new DeniedFamilyRequests();
        using var transport = new FamilyResponses(false)
        {
            Unavailable = scenario == "recover-transfer" ? "502" : null,
            Changed = scenario == "recover-offer" ? "502" : null
        };
        using var http = new HttpClient(online ? (HttpMessageHandler)transport : denied);
        AvaloniaTestDispatcher.EnsureStarted();
        var obstructedSave = false;
        var savingDecision = false;
        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: true, authenticated: online,
            clean: scenario == "recover-initial-clean", beforeLibrarySave:
            scenario is not ("recover-save" or "recover-initial-save-crash") ? null : number =>
            {
                if (number == 2 && !obstructedSave)
                {
                    if (scenario == "recover-initial-save-crash")
                        Environment.Exit(72);
                    obstructedSave = true;
                    root.CreateDirectory("retromind_tree.tmp");
                }
            }, queueCheckpoint: stage =>
            {
                if (savingDecision && stage == DownloadQueueCheckpoint.Synced)
                    Environment.Exit(73);
            });
        var calls = root.GetPath("installer-calls");
        if (scenario == "recover-stop-active")
        {
            var execution = desktop.RequestAsync(desktop.CurrentJob, repair: false, viaDownloadManager: true);
            try
            {
                await WaitForFileAsync(root.GetPath("running-502"));
                Assert.True(desktop.DecideRecovery(GogInstallDecision.Abandon));
                Assert.True(desktop.CurrentJob.GogPlan!.StopAfterCurrent);
                File.Delete(root.GetPath("fail-502"));
            }
            finally
            {
                File.Delete(root.GetPath("hold-502"));
            }
            var cancelled = await execution;
            Assert.Equal(DownloadState.Cancelled, cancelled.State);
            Assert.Equal(GogInstallComponentState.Applied, cancelled.GogPlan!.Dlcs!.Single(part => part.Product == "502").State);
            Assert.Equal(["123", "501", "502"], File.ReadAllLines(calls));
            return Finish();
        }
        var initial = scenario.StartsWith("recover-initial", StringComparison.Ordinal) || scenario is "recover-same-process" or "recover-save";
        if (initial)
        {
            var first = await desktop.RequestAsync(desktop.CurrentJob, repair: false, viaDownloadManager: true);
            Assert.Equal(DownloadState.RepairRequired, first.State);
            if (scenario == "recover-save")
            {
                Assert.Equal(DownloadReason.SavePending, first.Reason);
                Assert.Equal(["123", "501"], File.ReadAllLines(calls));
                Assert.True(first.GogPlan!.HasPendingSave);
                Directory.Delete(root.GetPath("retromind_tree.tmp"));
                var saved = await Decide(GogInstallDecision.Save);
                Assert.Equal(GogInstallComponentState.Applied, saved.GogPlan!.Dlcs!.Single(part => part.Product == "501").State);
                Assert.Equal(["123", "501"], File.ReadAllLines(calls));
                File.Delete(root.GetPath("fail-502"));
                Assert.Equal(DownloadState.Completed, (await Decide(GogInstallDecision.Continue)).State);
                Assert.Equal(["123", "501", "502", "503"], File.ReadAllLines(calls));
                return Finish();
            }
            if (scenario == "recover-initial-base")
            {
                Assert.Equal(["123"], File.ReadAllLines(calls));
                Assert.Equal(GogInstallComponentState.Failed, first.GogPlan!.Base.State);
            }
            else if (scenario == "recover-initial-first-dlc")
            {
                Assert.Equal(["123", "501"], File.ReadAllLines(calls));
                Assert.Equal(GogInstallComponentState.Applied, first.GogPlan!.Base.State);
                Assert.Equal("501", first.GogPlan.Next?.Product);
            }
            else
            {
                Assert.Equal(["123", "501", "502"], File.ReadAllLines(calls));
                Assert.Equal(GogInstallComponentState.Applied, first.GogPlan!.Base.State);
                Assert.Equal([GogInstallComponentState.Applied, GogInstallComponentState.Failed,
                        scenario == "recover-initial-dependent" ? GogInstallComponentState.Blocked : GogInstallComponentState.Ready],
                    first.GogPlan.Dlcs!.Select(part => part.State));
            }
            if (scenario != "recover-same-process")
                return Finish();
        }

        var before = desktop.CurrentJob;
        if (scenario.StartsWith("recover-history-", StringComparison.Ordinal))
        {
            await Task.Delay(150);
            Assert.Equal(before, desktop.CurrentJob);
            Assert.Equal(scenario.EndsWith("abort", StringComparison.Ordinal) ? DownloadState.Cancelled : DownloadState.Completed,
                desktop.CurrentJob.State);
            Assert.Equal(scenario.EndsWith("skip", StringComparison.Ordinal) ? new[] { "123", "501", "502", "503" } :
                new[] { "123", "501", "502" }, File.ReadAllLines(calls));
            return Finish();
        }

        Assert.Equal(DownloadState.RepairRequired, before.State);
        var next = before.GogPlan!.Next!;
        Assert.NotNull(next);
        if (scenario == "recover-saved-decision-crash")
        {
            savingDecision = true;
            await Decide(GogInstallDecision.Skip);
            throw new InvalidOperationException("The child should end during the durable queue checkpoint.");
        }
        if (scenario == "recover-unknown-approval-crash")
        {
            var skipped = await Decide(GogInstallDecision.Skip);
            Assert.Equal(DownloadReason.GogDependencyBlocked, skipped.Reason);
            Assert.False(desktop.CanDecideRecovery(GogInstallDecision.Continue));
            Assert.True(desktop.CanDecideRecovery(GogInstallDecision.AcceptUnknown));
            savingDecision = true;
            await Decide(GogInstallDecision.AcceptUnknown);
            throw new InvalidOperationException("The child should end after persisting the grouped decision.");
        }
        if (online)
        {
            var result = await Decide(GogInstallDecision.Redownload);
            Assert.Equal(DownloadState.RepairRequired, result.State);
            Assert.Equal(scenario switch { "recover-offer" => DownloadReason.GogOfferChanged,
                "recover-transfer" => DownloadReason.NetworkFailure, _ => DownloadReason.GogRecoveredSourceReady }, result.Reason);
            Assert.Equal(["123", "501", "502"], File.ReadAllLines(calls));
            Assert.Equal(scenario == "recover-redownload" ? new[] { "502" } : Array.Empty<string>(), transport.Downloads.ToArray());
            foreach (var original in before.GogPlan.Components.Where(part => part.Product != "502"))
                Assert.Equal(original, result.GogPlan!.Components.Single(part => part.Product == original.Product));
            if (scenario == "recover-redownload")
                Assert.NotEqual(next.Staging, result.GogPlan!.Dlcs!.Single(part => part.Product == "502").Staging);
            else
                Assert.Equal(next, result.GogPlan!.Next);
            return Finish();
        }

        switch (scenario)
        {
            case "recover-skip":
            case "recover-dependent":
            {
                var result = await Decide(GogInstallDecision.Skip);
                if (scenario == "recover-dependent")
                {
                    Assert.Equal(DownloadState.RepairRequired, result.State);
                    Assert.Equal(GogInstallComponentState.Blocked, result.GogPlan!.Dlcs!.Single(part => part.Product == "503").State);
                    Assert.False(desktop.CanDecideRecovery(GogInstallDecision.Continue));
                    result = await Decide(GogInstallDecision.ReleaseBlocked);
                }
                Assert.Equal(DownloadState.Completed, result.State);
                Assert.Equal(DownloadReason.GogInstallationLimited, result.Reason);
                Assert.Equal(GogInstallComponentState.Skipped, result.GogPlan!.Dlcs!.Single(part => part.Product == "502").State);
                Assert.True(desktop.Item.GogDlcInstallations!.Single(part => part.ProductId == "502").Incomplete);
                Assert.Equal(scenario == "recover-dependent" ? new[] { "123", "501", "502" } :
                    new[] { "123", "501", "502", "503" }, File.ReadAllLines(calls));
                break;
            }
            case "recover-abort":
                Assert.Equal(DownloadState.Cancelled, (await Decide(GogInstallDecision.Abandon)).State);
                Assert.Equal(["123", "501", "502"], File.ReadAllLines(calls));
                break;
            case "recover-uncertain":
                Assert.Equal(DownloadReason.GogInstallationUncertain, before.Reason);
                Assert.Equal(GogInstallComponentState.Uncertain, next.State);
                Assert.False(desktop.CanDecideRecovery(GogInstallDecision.Retry));
                Assert.Equal(DownloadState.Completed, (await Decide(GogInstallDecision.Skip)).State);
                Assert.True(desktop.Item.GogDlcInstallations!.Single(part => part.ProductId == "502").Incomplete);
                Assert.Equal(["123", "501", "502", "503"], File.ReadAllLines(calls));
                break;
            case "recover-source-missing":
            {
                var missing = await Decide(GogInstallDecision.Retry);
                Assert.Equal(GogInstallProblem.Source, missing.GogPlan!.Next!.Problem);
                Assert.True(desktop.CanDecideRecovery(GogInstallDecision.Redownload));
                Assert.Equal(["123", "501", "502"], File.ReadAllLines(calls));
                break;
            }
            case "recover-save-restart":
            {
                Assert.Equal(["123", "501"], File.ReadAllLines(calls));
                Assert.Equal(GogInstallComponentState.AppliedPendingSave, before.GogPlan!.Next!.State);
                var saved = await Decide(GogInstallDecision.Save);
                Assert.False(saved.GogPlan!.HasPendingSave);
                Assert.Equal("2.0", desktop.Item.GogDlcInstallations!.Single(part => part.ProductId == "501").InstalledVersion);
                Assert.Equal(["123", "501"], File.ReadAllLines(calls));
                File.Delete(root.GetPath("fail-502"));
                Assert.Equal(DownloadState.Completed, (await Decide(GogInstallDecision.Continue)).State);
                Assert.Equal(["123", "501", "502", "503"], File.ReadAllLines(calls));
                break;
            }
            case "recover-repeat":
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var result = await Decide(GogInstallDecision.Retry);
                    Assert.Equal(DownloadState.RepairRequired, result.State);
                    Assert.Equal(GogInstallComponentState.Failed, result.GogPlan!.Next!.State);
                    Assert.True(desktop.CanDecideRecovery(GogInstallDecision.Abandon));
                }
                await Task.Delay(150);
                Assert.Equal(["123", "501", "502", "502", "502"], File.ReadAllLines(calls));
                break;
            case "recover-two-failures":
            {
                File.Delete(root.GetPath("fail-501"));
                var middleFailed = await Decide(GogInstallDecision.Retry);
                Assert.Equal(DownloadState.RepairRequired, middleFailed.State);
                Assert.Equal("502", middleFailed.GogPlan!.Next!.Product);
                File.Delete(root.GetPath("fail-502"));
                Assert.Equal(DownloadState.Completed, (await Decide(GogInstallDecision.Retry)).State);
                Assert.Equal(["123", "501", "501", "502", "502", "503"], File.ReadAllLines(calls));
                break;
            }
            case "recover-after-decision":
            {
                Assert.Equal(GogInstallComponentState.Skipped, before.GogPlan.Dlcs!.Single(part => part.Product == "502").State);
                Assert.Equal(["123", "501", "502"], File.ReadAllLines(calls));
                Assert.Equal(DownloadReason.GogInstallationLimited, (await Decide(GogInstallDecision.Continue)).Reason);
                Assert.Equal(["123", "501", "502", "503"], File.ReadAllLines(calls));
                break;
            }
            case "recover-unknown-resume":
            {
                Assert.NotNull(before.GogPlan.DependencyApproval);
                Assert.False(desktop.CanDecideRecovery(GogInstallDecision.AcceptUnknown));
                Assert.Contains(before.GogPlan.ExecutionOrder(), part => part.Product == "503");
                Assert.Equal(DownloadReason.GogInstallationLimited, (await Decide(GogInstallDecision.Continue)).Reason);
                Assert.Equal(["123", "501", "502", "503"], File.ReadAllLines(calls));
                break;
            }
            default:
                File.Delete(root.GetPath("fail-502"));
                File.Delete(root.GetPath("fail-123"));
                var decision = next.State == GogInstallComponentState.Ready ? GogInstallDecision.Continue : GogInstallDecision.Retry;
                var completed = await Decide(decision);
                Assert.True(completed.State == DownloadState.Completed,
                    $"{scenario} ended in {completed.State}/{completed.Reason}. {string.Join(" ", desktop.UnexpectedWindows)}\n{desktop.LastProcessLog?.LogText}");
                Assert.True(completed.GogPlan!.IsApplied);
                Assert.Equal(scenario == "recover-base" ? new[] { "123", "123", "501", "502", "503" } :
                    new[] { "123", "501", "502", "502", "503" }, File.ReadAllLines(calls));
                break;
        }
        return Finish();

        async Task<DownloadJob> Decide(GogInstallDecision decision)
        {
            Assert.True(desktop.CanDecideRecovery(decision), $"{decision} unavailable, {desktop.CurrentJob.State}/{desktop.CurrentJob.Reason}");
            Assert.True(desktop.DecideRecovery(decision));
            using var timeout = new CancellationTokenSource(Timeout);
            while (desktop.CurrentJob is not { State: DownloadState.RepairRequired or DownloadState.Completed or DownloadState.Cancelled,
                       GogPlan.Decision: GogInstallDecision.None })
                await Task.Delay(20, timeout.Token);
            return desktop.CurrentJob;
        }

        int Finish()
        {
            Assert.Equal(0, denied.Count);
            Console.WriteLine($"E7b.4 {scenario}: {desktop.CurrentJob.State}/{desktop.CurrentJob.Reason}; " +
                $"installer runs={string.Join(",", File.ReadAllLines(calls))}; GOG={transport.Requests + denied.Count}");
            return 0;
        }
    }

    private static async Task WaitForFileAsync(string marker)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!File.Exists(marker))
            await Task.Delay(20, timeout.Token);
    }
}
