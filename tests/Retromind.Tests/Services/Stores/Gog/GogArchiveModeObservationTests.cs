using System.Text.Json.Nodes;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public async Task HistoricalPublicationDoesNotReadOrRewritePredecessorModes(int schema, bool changed)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.1", "historical", binParts: 2, legacyLayout: schema < 4);
        var path = ReceiptPath(fixture, old);
        var document = JsonNode.Parse(File.ReadAllBytes(path))!;
        document["schemaVersion"] = schema;
        foreach (var part in document["files"]!.AsArray())
            part!["fileIdentity"]!.AsObject().Remove("mode");
        File.WriteAllText(path, document.ToJsonString());
        if (changed)
            File.AppendAllText(fixture.PartPath(old), "changed");
        var before = File.ReadAllBytes(path);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, old).ToArray());
        var next = await fixture.Publish("11", "1.2", "replacement", [old], publicationBased: true, binParts: 2);
        Assert.Equal(GogArchivePackageReceipt.ArchiveLifecycleSchema, next.SchemaVersion);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(monitor.HasActivity());
        Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
        Assert.All(PartPaths(fixture, next), file => Assert.True(File.Exists(file)));
    }
}
