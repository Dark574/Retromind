using Retromind.Helpers;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Helpers;

public sealed class CacheDirectoryMigrationTests
{
    [Theory]
    [InlineData("source-parent")]
    [InlineData("destination-parent")]
    [InlineData("destination-child")]
    [InlineData("destination-dangling-file")]
    public async Task MigrationRejectsAliasesAndKeepsTheOriginalCache(string kind)
    {
        using var root = new TemporaryDirectory();
        var source = root.CreateDirectory("state/source");
        var original = root.CreateFile("state/source/gog/1.json", "source cache");
        var external = root.CreateFile("outside/gog/1.json", "outside cache");
        var destination = root.GetPath("target/cache");
        switch (kind)
        {
            case "source-parent":
                Directory.CreateSymbolicLink(root.GetPath("source-alias"), root.GetPath("state"));
                source = root.GetPath("source-alias/source");
                break;
            case "destination-parent":
                Directory.CreateSymbolicLink(root.GetPath("target"), root.GetPath("outside"));
                destination = root.GetPath("target");
                break;
            case "destination-child":
                Directory.CreateDirectory(destination);
                Directory.CreateSymbolicLink(Path.Combine(destination, "gog"), root.GetPath("outside/gog"));
                break;
            case "destination-dangling-file":
                Directory.CreateDirectory(Path.Combine(destination, "gog"));
                File.CreateSymbolicLink(Path.Combine(destination, "gog", "1.json"), root.GetPath("outside/missing.json"));
                break;
        }

        await CacheDirectoryMigrationHelper.MigrateAsync(source, destination, new HashSet<string> { ".json" }, "Test");

        Assert.Equal("source cache", File.ReadAllText(original));
        Assert.Equal("outside cache", File.ReadAllText(external));
        Assert.False(File.Exists(root.GetPath("outside/missing.json")));
        if (kind == "source-parent") Assert.False(Directory.Exists(destination));
    }
}
