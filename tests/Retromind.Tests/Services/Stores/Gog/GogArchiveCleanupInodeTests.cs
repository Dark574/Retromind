using System.Diagnostics;
using System.Text.Json.Nodes;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("removed")]
    [InlineData("partially removed")]
    [InlineData("shared receipt")]
    [InlineData("hardlink")]
    public async Task ReusedInodeInCleanupHistory_PreservesProtectionForLiveReferences(string scenario)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "historical payload");
        var replacement = await fixture.Publish("11", "2", "retained payload", [old]);
        var completion = Completion(fixture.Settings, replacement, old);
        if (scenario == "partially removed")
        {
            using var cancel = new CancellationTokenSource();
            var store = new GogArchiveManifestStore((step, _) =>
            {
                if (step == GogArchiveManifestCheckpoint.CleanupResultSaved)
                    cancel.Cancel();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.RunCleanupAsync(fixture.Settings, [completion], () => true, ct: cancel.Token));
        }
        else
            Assert.Equal(GogArchiveCleanupRun.Finished,
                await fixture.Store.RunCleanupAsync(fixture.Settings, [completion], () => true));

        var predecessor = await fixture.Publish("33", "1", "unrelated installer");
        var current = await fixture.Publish("33", "2", "unrelated replacement", [predecessor]);
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Empty(overview.Issues);
        var historical = Assert.Single(overview.Receipts, item => item.GenerationId == old.GenerationId);
        Assert.Contains(0, historical.RemovedPartIndices);
        Assert.Equal(scenario != "partially removed", historical.IsFullyRemoved);

        // Simulate the filesystem recycling a removed part's inode without depending on allocation order.
        var receiptPath = Path.Combine(fixture.Archive, historical.Assignment.RelativePath, historical.FileName);
        var receipt = JsonNode.Parse(await File.ReadAllTextAsync(receiptPath))!;
        var identity = receipt["files"]![0]!["fileIdentity"]!["identity"]!;
        var actual = predecessor.Files[0].FileIdentity.Identity;
        identity["inode"] = actual.Inode;
        identity["deviceMajor"] = actual.DeviceMajor;
        identity["deviceMinor"] = actual.DeviceMinor;
        await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());

        var link = fixture.Root.GetPath("hardlink");
        if (scenario == "shared receipt")
            await fixture.AddSharedReceipt(predecessor,
                new("44", "Shared reference", predecessor.Assignment.RelativePath, "33"));
        if (scenario == "hardlink")
        {
            using var process = Process.Start("ln", [fixture.PartPath(predecessor), link])!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.Empty(preview.Overview.Issues);
        var reason = scenario is "partially removed" or "shared receipt"
            ? GogArchiveCleanupReason.SharedFiles
            : GogArchiveCleanupReason.None;
        Assert.Equal(reason, Find(preview, predecessor).Reason);

        await fixture.Store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, current, predecessor)], () => true);

        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        Assert.True(File.Exists(fixture.PartPath(current)));
        Assert.Equal(scenario != "removed", File.Exists(fixture.PartPath(predecessor)));
        Assert.Equal(scenario == "hardlink", File.Exists(link));
    }
}
