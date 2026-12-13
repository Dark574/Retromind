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
}
