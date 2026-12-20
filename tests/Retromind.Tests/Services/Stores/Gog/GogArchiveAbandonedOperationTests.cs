using System.Text.Json;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static void SeedHistoricalPreflight(Fixture fixture, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, Guid operation)
    {
        var cleanup = new GogArchiveCleanupProgress(operation, replacement.GenerationId,
            fixture.Settings.GogCleanupConsent!.Value,
            [.. previous.Files.Select((_, index) => new GogArchiveCleanupStep(index, GogArchiveCleanupStepState.Changed))]);
        EditReceipt(fixture, previous, json => json["cleanup"] = JsonSerializer.SerializeToNode(cleanup, JsonOptionsForAbandonment));
    }



    [Theory]
    [InlineData("changed")]
    [InlineData("mode")]
    [InlineData("missing")]
    [InlineData("unknown-workspace")]
    [InlineData("uncertain")]
    [InlineData("removed")]
    public async Task AbandonedOperation_ProtectsActualOrUncertainPhysicalProgress(string problem)
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "previous", legacyLayout: true);
        var next = await f.Publish("11", "2", "next", [previous]);
        var steps = previous.Files.Select((_, index) => new GogArchiveCleanupStep(index,
            index == 0 && problem == "uncertain" ? GogArchiveCleanupStepState.Uncertain :
            index == 0 && problem == "removed" ? GogArchiveCleanupStepState.Removed : GogArchiveCleanupStepState.Changed));
        var cleanup = new GogArchiveCleanupProgress(Guid.NewGuid(), next.GenerationId,
            f.Settings.GogCleanupConsent!.Value, [.. steps]);
        EditReceipt(f, previous, json => json["cleanup"] = JsonSerializer.SerializeToNode(cleanup, JsonOptionsForAbandonment));
        var path = f.PartPath(previous);
        switch (problem)
        {
            case "changed": File.AppendAllText(path, "modified"); break;
            case "mode": File.SetUnixFileMode(path, UnixFileMode.UserRead); break;
            case "missing": File.Delete(path); break;
            case "unknown-workspace": Directory.CreateDirectory(Path.Combine(f.Archive, ".retromind-removal-" + Guid.NewGuid().ToString("N"))); break;
        }
        var overview = await ReadRemovalOverview(f);
        var safePreflight = problem is "changed" or "missing" or "mode";
        Assert.Equal(safePreflight, Plan(f, overview, previous).CanPlan);
        Assert.Equal(safePreflight, Plan(f, overview, next).CanPlan);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedOperation_MissingPreflightPartCanBeRemovedByCurrentSelection(bool missingEntryPoint)
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "previous", legacyLayout: true);
        var next = await f.Publish("11", "2", "next", [previous]);
        var missingIndex = missingEntryPoint ? 0 : 1;
        File.Delete(Path.Combine(f.Archive, previous.SourceDirectory, previous.Files[missingIndex].RelativePath));
        var cleanup = new GogArchiveCleanupProgress(Guid.NewGuid(), next.GenerationId,
            f.Settings.GogCleanupConsent!.Value,
            [new(missingIndex, GogArchiveCleanupStepState.Missing)]);
        EditReceipt(f, previous, json => json["cleanup"] = JsonSerializer.SerializeToNode(cleanup, JsonOptionsForAbandonment));
        var overview = await ReadRemovalOverview(f);
        var plan = Plan(f, overview, previous);
        Assert.True(plan.CanPlan, plan.Block.ToString());
        Assert.True(plan.SupersedesCleanup);
        Assert.Single(plan.Files, file => file.State == ArchiveFileState.Missing);
        Assert.Equal(None, await Delete(f, previous));
        Assert.All(PartPaths(f, previous), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
        Assert.DoesNotContain((await ReadRemovalOverview(f)).Receipts, r => r.GenerationId == previous.GenerationId);
    }







    [Fact]
    public async Task AbandonedOperation_ManualTakeoverUsesCurrentSelectionWithoutHistoricalHash()
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "previous", legacyLayout: true);
        RemoveRecordedModes(f, previous, 3);
        var next = await f.Publish("11", "2", "next", [previous], historicalReceipt: true);
        SeedHistoricalPreflight(f, previous, next, Guid.NewGuid());
        // Model the historically undifferentiated Changed state: file stamps
        // match the persisted observation, but the verified digests do not.
        var path = f.PartPath(previous);
        File.WriteAllText(path, "altered!");
        var folder = Path.GetDirectoryName(path)!;
        using var directory = new Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle(folder,
            Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(folder)!.Value);
        EditReceipt(f, previous, json =>
        {
            var part = json["files"]!.AsArray().Single(node => (string?)node!["relativePath"] == Path.GetFileName(path))!;
            var stamp = JsonSerializer.SerializeToNode(directory.ObserveFile(Path.GetFileName(path))!.Value, JsonOptionsForAbandonment)!.AsObject();
            stamp.Remove("mode");
            part["fileIdentity"] = stamp;
        });
        Assert.True(Plan(f, await ReadRemovalOverview(f), previous).CanPlan);
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, previous).Concat(PartPaths(f, next)));
        Assert.Equal(None, await Delete(f, previous));
        Assert.All(PartPaths(f, previous), file => Assert.False(File.Exists(file)));
        Assert.All(PartPaths(f, next), file => Assert.True(File.Exists(file)));
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
    }









    private static readonly JsonSerializerOptions JsonOptionsForAbandonment = new(JsonSerializerDefaults.Web);
}
