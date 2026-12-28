using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PublicationDoesNotReadOrRewritePredecessorsWithUnknownModes(bool versionsDirectory, bool changed)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.1", "historical", binParts: 2, legacyLayout: versionsDirectory);
        Assert.Equal(versionsDirectory ? GogArchivePublicationLayout.SeparateDirectory : GogArchivePublicationLayout.Flat, old.Layout);
        var path = ReceiptPath(fixture, old);
        RemoveRecordedModes(fixture, old);
        if (changed)
            File.AppendAllText(fixture.PartPath(old), "changed");
        var before = File.ReadAllBytes(path);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, old).ToArray());
        var next = await fixture.Publish("11", "1.2", "replacement", [old], binParts: 2);
        Assert.Equal(GogArchivePackageReceipt.CurrentSchema, next.SchemaVersion);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(monitor.HasActivity());
        Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
        Assert.All(PartPaths(fixture, next), file => Assert.True(File.Exists(file)));
    }
}
