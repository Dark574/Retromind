using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateMount_FlatReleasesOnlyTheSelectedOldFilesAcrossSuccessiveUpdates(bool adopted)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: true);
        var old = adopted ? await fixture.AdoptInPlace(version: "1") :
            await fixture.Publish("11", "1", "original", platform: GogInstallPlatform.Linux);
        if (adopted)
            RemoveRecordedModes(fixture, old, 2);
        var album = Path.Combine(fixture.Archive, old.Assignment.RelativePath);
        var extra = fixture.Root.CreateFile($"Archive/{old.Assignment.RelativePath}/manual.pdf", "keep this");
        var next = await fixture.Publish("11", "2", "next", [old], GogInstallPlatform.Linux, installerFileName: "setup_2.sh");
        Assert.Equal(old.Assignment.RelativePath, next.SourceDirectory);
        RemountWithSpare(fixture);
        var restarted = new GogArchiveManifestStore();
        var preview = await restarted.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var selected = await restarted.PrepareCleanupAsync(fixture.Settings, preview, Find(preview, old), default);
        using var proof = Assert.IsType<GogArchiveManualCleanupProof>(selected.ManualProof);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await restarted.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default)).Status);
        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(next)));
        Assert.True(Directory.Exists(album));

        var third = await fixture.Publish("11", "3", "third", [next], GogInstallPlatform.Linux, installerFileName: "setup_3.sh");
        Assert.Equal(GogArchiveCleanupRun.Finished, await restarted.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, third, next)], () => true));
        Assert.False(File.Exists(fixture.PartPath(next)));
        var fourth = await fixture.Publish("11", "4", "fourth", [third], GogInstallPlatform.Linux, installerFileName: "setup_4.sh");
        Assert.Equal(GogArchiveCleanupRun.Finished, await restarted.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, fourth, third)], () => true));
        Assert.False(File.Exists(fixture.PartPath(third)));
        Assert.Equal("fourth", File.ReadAllText(fixture.PartPath(fourth)));
        Assert.Equal("keep this", File.ReadAllText(extra));
        Assert.True(Directory.Exists(album));
        var final = await new GogArchiveManifestStore().LoadOverviewAsync(fixture.Settings);
        Assert.Empty(final.Issues);
        Assert.Equal(3, final.Receipts.Count(receipt => receipt.IsFullyRemoved));
    }
}
