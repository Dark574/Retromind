using System.Text.Json.Nodes;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Tests.TestInfrastructure;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Published025QueueContractRemainsReadable(bool envelope)
    {
        using var root = new TemporaryDirectory();
        // Exact public DownloadJob fields and numeric enum values from v0.2.5-alpha.
        const string job = """
            {"Id":"11111111-1111-1111-1111-111111111111","ItemId":"game","Store":0,"Kind":0,"Revision":"",
             "Automatic":false,"OverrideWindow":false,"InstallRequested":false,"State":5,"Reason":0,
             "PayloadReady":false,"Platform":"linux","RepairRequested":false,"StoreGameId":"1301888900",
             "PayloadRevision":null,"PendingInstallation":null}
            """;
        var path = root.CreateFile("downloads.json", envelope ? "{\"IsPaused\":true,\"Jobs\":[" + job + "]}" : "[" + job + "]");
        using var queue = new DownloadQueueStore(path);
        var state = queue.Load();
        Assert.Equal(envelope, state.IsPaused);
        var loaded = Assert.Single(state.Jobs);
        Assert.Equal(DownloadState.Paused, loaded.State);
        Assert.Null(loaded.ArchiveInstallConsent);
    }

    [Fact]
    public async Task DevelopmentManifestCannotBeInitializedOrOverwritten()
    {
        using var fixture = new Fixture();
        var receipt = await fixture.Publish("11", "1", "previous");
        var path = Path.Combine(fixture.Archive, GogArchiveManifest.FileName);
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        document["schemaVersion"] = 1;
        File.WriteAllText(path, document.ToJsonString());
        var bytes = File.ReadAllBytes(path);
        var observed = await fixture.Store.LoadAsync(fixture.Settings);
        Assert.Equal(GogArchiveManifestStatus.UnsupportedVersion, observed.Status);
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked, (await fixture.Store.SaveAsync(fixture.Settings, observed,
            new("11", "Game", receipt.SourceDirectory))).Status);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.True(File.Exists(fixture.PartPath(receipt)));
    }

    [Fact]
    public async Task SuppressionSurvivesRestartAndAllowsExplicitManualRemoval()
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var enabled = new Fixture(root: fixture.Root, confirmed: settings, enableCleanup: false);
        var receipt = await enabled.AdoptInPlace(version: "1", explicitBinding: true);
        await enabled.Store.SuppressAutomaticRemovalAsync(settings, receipt, default);
        var replacement = await enabled.Publish("11", "2", "next", [receipt], platform: GogInstallPlatform.Linux);
        var store = new GogArchiveManifestStore();
        await store.RunCleanupAsync(settings, [], () => true);
        Assert.True(File.Exists(enabled.PartPath(receipt)));
        Assert.True(File.Exists(Path.Combine(enabled.Archive, GogArchiveManifestStore.SuppressionsFile)));
        Assert.Equal(ArchiveRemovalBlock.None, await Delete(enabled, receipt));
        Assert.False(File.Exists(enabled.PartPath(receipt)));
        Assert.True(File.Exists(enabled.PartPath(replacement)));
    }
    [Fact]
    public async Task CurrentBackupCarriesNegativeDecisionsAndRejectsMissingRequiredDocument()
    {
        using var fixture = new Fixture();
        var receipt = await fixture.AdoptInPlace(version: "1", explicitBinding: true);
        await fixture.Store.SuppressAutomaticRemovalAsync(fixture.Settings, receipt, default);
        var backup = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(Retromind.Services.MetadataArchiveBackupStatus.Complete, backup.Status);
        Assert.Contains(backup.Data!.Files, f => f.Path == GogArchiveManifestStore.SuppressionsFile);
        var path = Path.Combine(fixture.Archive, GogArchiveManifestStore.SuppressionsFile);
        var bytes = File.ReadAllBytes(path);
        File.Delete(path);
        Assert.Equal(GogArchiveManifestStatus.UnsupportedVersion, (await fixture.Store.LoadAsync(fixture.Settings)).Status);
        Assert.Equal(GogArchiveCleanupRun.Protected, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        File.WriteAllBytes(path, bytes);
        Assert.Equal(GogArchiveManifestStatus.Ready, (await fixture.Store.LoadAsync(fixture.Settings)).Status);
        Assert.True(File.Exists(fixture.PartPath(receipt)));
    }

}
