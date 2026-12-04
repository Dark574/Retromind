using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class FolderImportPlanTests
{
    [Fact]
    public async Task Reimport_AppendsByExistingPortablePathAndKeepsMissingEarlierDiscs()
    {
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Fixture.AppImage")));
        var firstPath = root.CreateFile("ROMs/Quest (Disc 1).cue", "FILE \"Track 1.bin\" BINARY\n");
        root.CreateFile("ROMs/Track 1.bin", "first");
        var source = root.GetPath("ROMs");
        var importer = new ImportService();
        var first = Assert.Single(await importer.ImportFromFolderAsync(source, [".cue", ".bin"]));
        first.Title = "My edited title";
        first.Description = "Manual metadata";
        first.IsFavorite = true;
        first.PlayCount = 7;
        first.EmulatorId = "fixture-emulator";
        var existingDisc = Assert.Single(first.Files);
        existingDisc.Kind = MediaFileKind.LibraryRelative;
        existingDisc.Path = "ROMs/Quest (Disc 1).cue";
        var existingId = first.Id;
        var secondPath = root.CreateFile("ROMs/Quest (Disc 2).cue", "FILE \"Track 2.bin\" BINARY\n");
        root.CreateFile("ROMs/Track 2.bin", "second");
        var rediscovered = await importer.ImportFromFolderAsync(source, [".cue", ".bin"]);
        var plan = FolderImportPlan.Create(rediscovered, [first]);
        Assert.Empty(plan.NewItems);
        var batch = Assert.Single(plan.DiscAdditions);
        Assert.Same(first, batch.Item);
        var second = Assert.Single(batch.Files);
        Assert.Equal(MediaFileKind.LibraryRelative, second.Kind);
        Assert.Equal("ROMs/Quest (Disc 2).cue", second.Path);
        first.Files.AddRange(batch.Files);
        Assert.Same(existingDisc, first.Files[0]);
        Assert.Equal(existingId, first.Id);
        Assert.Equal("My edited title", first.Title);
        Assert.Equal("Manual metadata", first.Description);
        Assert.True(first.IsFavorite);
        Assert.Equal(7, first.PlayCount);
        Assert.Equal("fixture-emulator", first.EmulatorId);
        Assert.Empty(FolderImportPlan.Create(rediscovered, [first]).DiscAdditions);
        var playlist = new LaunchPlaylistService(root.CreateDirectory("Library"), new RecordingErrorService())
            .ResolveLaunchFilePath(first, ["Test"], usePlaylistForMultiDisc: true);
        Assert.Equal([firstPath, secondPath], File.ReadAllLines(playlist!));

        File.Delete(firstPath);
        root.CreateFile("ROMs/Quest (Disc 3).cue", "FILE \"Track 3.bin\" BINARY\n");
        root.CreateFile("ROMs/Track 3.bin", "third");
        var remaining = await importer.ImportFromFolderAsync(source, [".cue"]);
        var third = Assert.Single(Assert.Single(FolderImportPlan.Create(remaining, [first]).DiscAdditions).Files);
        Assert.Equal(3, third.Index);
        Assert.Same(existingDisc, first.Files[0]);
        Assert.Equal(2, first.Files.Count);
    }

    [Fact]
    public void Reimport_DoesNotMergeAcrossMultipleOwnersOrConflictingDiscSlots()
    {
        using var root = new TemporaryDirectory();
        MediaFileRef Disc(string filename, int number) => new() { Path = root.GetPath(filename), Index = number };
        var first = Disc("Quest (Disc 1).cue", 1);
        var second = Disc("Quest (Disc 2).cue", 2);
        var incoming = new MediaItem("Quest") { Files = [first, second] };
        var alias1 = new MediaItem("Edited A") { Files = [first] };
        var alias2 = new MediaItem("Edited B") { Files = [second] };
        var ambiguous = FolderImportPlan.Create([incoming], [alias1, alias2]);
        Assert.Empty(ambiguous.NewItems);
        Assert.Empty(ambiguous.DiscAdditions);

        var alternative = Disc("Quest (Disc 2).chd", 2);
        alias1.Files.Add(alternative);
        Assert.Empty(FolderImportPlan.Create([incoming], [alias1]).DiscAdditions);
        Assert.Equal([first, alternative], alias1.Files);

        var unsetIndex = new MediaItem("Existing unnumbered reference")
        {
            Files = [new MediaFileRef { Path = first.Path }]
        };
        Assert.Empty(FolderImportPlan.Create([incoming], [unsetIndex]).DiscAdditions);
    }
}
