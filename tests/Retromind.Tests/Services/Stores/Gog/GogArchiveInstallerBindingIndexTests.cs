using System.Collections.Immutable;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveInstallerBindingIndexTests
{
    [Theory]
    [InlineData("11", "Game", "base.exe", null, true)]
    [InlineData("11", "Game/Sub", "base.exe", null, true)]
    [InlineData("11", "Games", "base.exe", null, false)]
    [InlineData("11", "game", "base.exe", null, false)]
    [InlineData("11", "Game", "base.exe", "extra-1.bin", false)]
    [InlineData("11", "Game", "base.exe", "EXTRA-1.BIN", true)]
    [InlineData("12", "Game", "dlc.exe", "dlc.exe", true)]
    [InlineData("12", "Game", "DLC.EXE", null, false)]
    [InlineData("12", "Game/Sub", "dlc.exe", null, false)]
    [InlineData("12", "Game", "dlc.exe", "extra-1.bin", false)]
    [InlineData("14", ".", "free.exe", null, true)]
    [InlineData("14", "Game", "dlc.exe", null, false)]
    public void ReadIndexMatchesTheLiveBindingCheck(string product, string folder, string first, string? second, bool expected)
    {
        var snapshot = new GogArchiveManifestSnapshot(GogArchiveManifestStatus.Ready, Document:
            new(GogArchiveManifest.CurrentSchema, "test-archive",
            [
                new("11", "Game", "Game", InstallerSets: [new("Game", "base.exe")], DirectoryWide: true),
                new("12", "DLC", "Game", "11", [new("Game", "dlc.exe")]),
                new("13", "Other DLC", "Game", "11", [new("Game", "extra-1.bin")]),
                new("14", "Root scope", ".")
            ]));
        var assignment = snapshot.Assignments.Single(item => item.ProductId == product);
        string[] names = second == null ? [first] : [first, second];
        var index = new GogArchiveInstallerBindingIndex(snapshot);
        Assert.Equal(expected, GogArchiveManifestStore.IncludesInstaller(snapshot.Assignments, assignment, folder, names));
        Assert.Equal(expected, index.Includes(assignment, folder, names));

        var next = snapshot with { Document = snapshot.Document! with { Assignments = snapshot.Assignments.RemoveAt(2) } };
        Assert.Equal(GogArchiveManifestStore.IncludesInstaller(next.Assignments, assignment, folder, names),
            new GogArchiveInstallerBindingIndex(next).Includes(assignment, folder, names));
        Assert.Equal(expected, index.Includes(assignment, folder, names));
    }

    [Fact]
    public void ReadIndexMatchesLiveBindingAcrossDirectoryScopesAndMultipartOwnership()
    {
        string[] scopes = [".", "Game", "Game/Sub", "Other", "game"];
        string[] sources = [".", "Game", "Game/Sub", "Games", "Other", "game"];
        string[] parts = ["setup.exe", "setup-1.bin", "setup-2.bin"];
        string[][] packages = [[], [parts[0]], [parts[1]], parts, [parts[0], parts[1]],
            [parts[1], parts[2]], [parts[0], parts[0]], ["SETUP.EXE", parts[1]]];

        foreach (var scope in scopes)
        foreach (var directoryWide in new[] { false, true })
        foreach (var ownMask in Enumerable.Range(0, 8))
        foreach (var foreignMask in Enumerable.Range(0, 8))
        {
            var own = new GogArchiveAssignment("11", "Game", scope, InstallerSets: References(scope == "." ? "Game" : scope, ownMask),
                DirectoryWide: directoryWide);
            var foreign = new GogArchiveAssignment("12", "DLC", "Game", "11", References("Game", foreignMask));
            var nested = new GogArchiveAssignment("13", "Other", "Game/Sub", "11", References("Game/Sub", 7 ^ foreignMask));
            var sameNamesElsewhere = new GogArchiveAssignment("14", "Independent", "Other", InstallerSets: References("Other", foreignMask));
            GogArchiveAssignment[] assignments = [own, foreign, nested, sameNamesElsewhere];
            var index = new GogArchiveInstallerBindingIndex(assignments);

            // Some deliberately overlapping explicit references are invalid as a manifest. The
            // membership helper must nevertheless make the same conservative decision for both inputs.
            foreach (var assignment in assignments)
            foreach (var source in sources)
            foreach (var names in packages)
                Assert.Equal(GogArchiveManifestStore.IncludesInstaller(assignments, assignment, source, names),
                    index.Includes(assignment, source, names));
        }

        ImmutableArray<GogArchiveInstallerReference> References(string directory, int mask) =>
            [.. parts.Where((_, index) => (mask & (1 << index)) != 0).Select(name => new GogArchiveInstallerReference(directory, name))];
    }

    [Fact]
    public void IndependentManifestSnapshotsRetainTheirOwnBindingDecisions()
    {
        var game = new GogArchiveAssignment("11", "Game", "Game");
        var dlc = new GogArchiveAssignment("12", "DLC", "Game", "11", [new("Game", "dlc.exe")]);
        string[] parts = ["setup.exe", "setup-1.bin", "setup-2.bin"];
        GogArchiveAssignment[] original = [game, dlc];
        var oldIndex = new GogArchiveInstallerBindingIndex(original);
        Assert.True(oldIndex.Includes(game, "Game", parts));

        var moved = dlc with { InstallerSets = dlc.BoundInstallers.Add(new("Game", "setup-1.bin")) };
        GogArchiveAssignment[] changed = [game, moved];
        var newIndex = new GogArchiveInstallerBindingIndex(changed);
        Assert.False(newIndex.Includes(game, "Game", parts));
        Assert.Equal(GogArchiveManifestStore.IncludesInstaller(changed, game, "Game", parts),
            newIndex.Includes(game, "Game", parts));
        Assert.True(oldIndex.Includes(game, "Game", parts));

        var rebound = game with { RelativePath = "Other", InstallerSets = [new("Other", "setup.exe")] };
        GogArchiveAssignment[] relocated = [rebound, moved with { BaseProductId = null }];
        var relocatedIndex = new GogArchiveInstallerBindingIndex(relocated);
        Assert.False(relocatedIndex.Includes(rebound, "Game", parts));
        Assert.True(relocatedIndex.Includes(rebound, "Other", parts));
        Assert.Equal(GogArchiveManifestStore.IncludesInstaller(relocated, rebound, "Other", parts),
            relocatedIndex.Includes(rebound, "Other", parts));
    }
}
