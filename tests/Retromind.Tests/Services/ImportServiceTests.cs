using System.Net.Sockets;
using System.Runtime.InteropServices;
using Retromind.Services;

namespace Retromind.Tests.Services;

public sealed class ImportServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly ImportService _service = new();

    [Fact]
    public async Task RecursiveImport_GroupsOnlyUnambiguousMarkedFilesInTheSameSourceFolder()
    {
        foreach (var directory in new[] { "Games", "Other", "DiscSets" })
            Directory.CreateDirectory(Path.Combine(_root, directory));
        WriteFile("Games/Twin.rom");
        WriteFile("Games/Twin.chd");
        WriteFile("Other/Twin.rom");
        WriteFile("Games/Quest (Disc 1).rom");
        WriteFile("Games/Quest (Disc 2).rom");
        WriteFile("Other/Quest (Disc 1).rom");
        WriteFile("Other/Quest (Disc 2).rom");
        WriteFile("DiscSets/Story (Disc 1).chd");
        WriteFile("DiscSets/Story (Disc 2).chd");
        WriteFile("DiscSets/Story (Disc 1).rom");
        WriteFile("DiscSets/Story (Disc 2).rom");
        WriteFile("DiscSets/Scenario (Side A).rom");
        WriteFile("DiscSets/Scenario_Scen.rom");
        WriteFile("DiscSets/Invalid (Disc 0).rom");
        WriteFile("DiscSets/Invalid (Disc 1).rom");

        var results = await _service.ImportFromFolderAsync(_root, [".rom", ".chd"]);

        var twins = results.Where(x => x.Title == "Twin").ToList();
        Assert.Equal(3, twins.Count);
        Assert.All(twins, x => Assert.Single(x.Files));
        var quests = results.Where(x => x.Title == "Quest").ToList();
        Assert.Equal(2, quests.Count);
        Assert.All(quests, x =>
        {
            Assert.Equal(new int?[] { 1, 2 }, x.Files.Select(file => file.Index));
            Assert.Single(x.Files.Select(file => Path.GetDirectoryName(file.Path)).Distinct());
        });
        var story = results.Where(x => x.Title == "Story").ToList();
        Assert.Equal(2, story.Count);
        Assert.All(story, x =>
        {
            Assert.Equal(2, x.Files.Count);
            Assert.Single(x.Files.Select(file => Path.GetExtension(file.Path)).Distinct());
        });
        var scenario = Assert.Single(results, x => x.Title == "Scenario");
        Assert.Equal(new[] { "Side A", "Scen" }, scenario.Files.Select(file => file.Label));
        var invalid = results.Where(x => x.Title is "Invalid" or "Invalid (Disc 0)").ToList();
        Assert.Equal(2, invalid.Count);
        Assert.All(invalid, x => Assert.Single(x.Files));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportFromFolderAsync_AppliesExtensionListAndOptInIndependently(bool includeWithoutExtension, bool specifyRom)
    {
        Directory.CreateDirectory(Path.Combine(_root, "Set", "Nested"));
        Directory.CreateDirectory(Path.Combine(_root, ".hidden-folder"));
        WriteFile("Game.ROM");
        WriteFile("Set/Nested/Extensionless");
        WriteFile("Set/Manual.pdf");
        WriteFile(".hidden");
        WriteFile(".hidden.rom");
        WriteFile(".hidden-folder/Private");
        var progress = new RecordingProgress();

        var result = await _service.ImportFromFolderAsync(_root, specifyRom ? [" .rom "] : [], progress,
            includeFilesWithoutExtension: includeWithoutExtension);

        var expected = new List<string>();
        if (includeWithoutExtension) expected.Add(Path.Combine(_root, "Set/Nested/Extensionless"));
        if (specifyRom) expected.Add(Path.Combine(_root, "Game.ROM"));
        Assert.Equal(expected, result.Select(item => Assert.Single(item.Files).Path));
        var scan = progress.Values.Last(value => value.Stage == FolderImportStage.ScanningFiles);
        Assert.Equal(expected.Count, scan.MatchingFileCount);
        if (includeWithoutExtension)
            Assert.Equal(3, scan.FilesScanned);
        Assert.Equal(expected.Count, progress.Values.Last().CompletedCount);
    }

    [Fact]
    public async Task ImportFromFolderAsync_OptInSkipsSpecialFilesBeforeReadingCueDescriptors()
    {
        Directory.CreateDirectory(_root);
        WriteFile("Ordinary");
        Assert.Equal(0, MakeFifo(Path.Combine(_root, "Pipe"), 0x180)); // 0600
        Assert.Equal(0, MakeFifo(Path.Combine(_root, "Pipe.cue"), 0x180));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(_root, "Socket")));

        var result = await _service.ImportFromFolderAsync(_root, ["cue"], includeFilesWithoutExtension: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Path.Combine(_root, "Ordinary"), Assert.Single(Assert.Single(result).Files).Path);
    }

    [Fact]
    public async Task ImportFromFolderAsync_OptInPreservesSymlinkPathsAndRecursesIntoLinkedDirectories()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".targets"));
        WriteFile(".targets/Inside");
        WriteFile(".target");
        File.CreateSymbolicLink(Path.Combine(_root, "BareLink"), ".target");
        File.CreateSymbolicLink(Path.Combine(_root, "TypedLink.rom"), ".target");
        File.CreateSymbolicLink(Path.Combine(_root, "Broken"), "not-present");
        Directory.CreateSymbolicLink(Path.Combine(_root, "Alias"), ".targets");

        var legacy = await _service.ImportFromFolderAsync(_root, ["rom"]);
        var optedIn = await _service.ImportFromFolderAsync(_root, ["rom"], includeFilesWithoutExtension: true);

        Assert.Equal("TypedLink", Assert.Single(legacy).Title);
        Assert.Equal(["BareLink", "Inside", "TypedLink"], optedIn.Select(item => item.Title));
        Assert.Equal([Path.Combine(_root, "BareLink"), Path.Combine(_root, "Alias/Inside"), Path.Combine(_root, "TypedLink.rom")],
            optedIn.Select(item => Assert.Single(item.Files).Path));
        Assert.Equal(".target", new FileInfo(Path.Combine(_root, "BareLink")).LinkTarget);
    }

    [Fact]
    public async Task ImportFromFolderAsync_OptInGroupsDiscsAndSuppressesExtensionlessCuePayloads()
    {
        Directory.CreateDirectory(_root);
        WriteFile("Game (Disc 1).cue", "FILE \"TrackData\" BINARY\n");
        WriteFile("TrackData");
        WriteFile("Game (Disc 2)");
        var progress = new RecordingProgress();

        var result = await _service.ImportFromFolderAsync(_root, ["cue"], progress, includeFilesWithoutExtension: true);

        var game = Assert.Single(result);
        Assert.Equal("Game", game.Title);
        Assert.Equal([1, 2], game.Files.Select(file => file.Index));
        Assert.Equal(["Game (Disc 1).cue", "Game (Disc 2)"], game.Files.Select(file => Path.GetFileName(file.Path)));
        Assert.Contains(progress.Values, value => value.Stage == FolderImportStage.ReadingCueFiles && value.CompletedCount == 1);
    }

    [Fact]
    public async Task ImportFromFolderAsync_OptInSkipsAnInaccessibleSubtreeAndHandlesAMissingRoot()
    {
        var denied = Path.Combine(_root, "Denied");
        Directory.CreateDirectory(denied);
        WriteFile("Ordinary");
        WriteFile("Denied/Inner");
        var mode = File.GetUnixFileMode(denied);
        File.SetUnixFileMode(denied, UnixFileMode.None);
        try
        {
            var result = await _service.ImportFromFolderAsync(_root, [], includeFilesWithoutExtension: true);
            Assert.Contains(result, item => item.Title == "Ordinary");
            if (geteuid() != 0)
                Assert.DoesNotContain(result, item => item.Title == "Inner");
            Assert.Empty(await _service.ImportFromFolderAsync(Path.Combine(_root, "Missing"), [],
                includeFilesWithoutExtension: true));
        }
        finally
        {
            File.SetUnixFileMode(denied, mode);
        }
    }

    [Fact]
    public async Task ImportFromFolderAsync_UsesCueInsteadOfReferencedTrackFiles()
    {
        Directory.CreateDirectory(_root);
        WriteFile("Breath of Fire III (Track 1).bin");
        WriteFile("Breath of Fire III (Track 2).bin");
        WriteFile(
            "Breath of Fire III.cue",
            "FILE \"Breath of Fire III (Track 1).bin\" BINARY\n" +
            "FILE \"Breath of Fire III (Track 2).bin\" BINARY\n");
        WriteFile("Front Mission III.chd");
        WriteFile("Unreferenced Bonus.bin");

        var result = await _service.ImportFromFolderAsync(_root, ["cue", "bin", "chd"]);

        Assert.Equal(3, result.Count);
        Assert.Contains(result, item => item.Title == "Breath of Fire III" &&
                                        item.Files.Count == 1 &&
                                        item.Files[0].Path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result, item => item.Title == "Front Mission III");
        Assert.Contains(result, item => item.Title == "Unreferenced Bonus");
    }

    [Fact]
    public async Task ImportFromFolderAsync_GroupsMultiDiscCueFiles()
    {
        Directory.CreateDirectory(_root);
        for (var disc = 1; disc <= 3; disc++)
        {
            var baseName = $"Final Fantasy VII (Disc {disc})";
            WriteFile(baseName + ".bin");
            WriteFile(baseName + ".cue", $"FILE \"{baseName}.bin\" BINARY\n");
        }

        var result = await _service.ImportFromFolderAsync(_root, ["cue", "bin"]);

        var game = Assert.Single(result);
        Assert.Equal("Final Fantasy VII", game.Title);
        Assert.Equal([1, 2, 3], game.Files.Select(file => file.Index));
        Assert.All(game.Files, file =>
            Assert.EndsWith(".cue", file.Path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ImportFromFolderAsync_DoesNotSuppressPayloadWhenCueIsNotSelected()
    {
        Directory.CreateDirectory(_root);
        WriteFile("Game.bin");
        WriteFile("Game.cue", "FILE \"Game.bin\" BINARY\n");

        var result = await _service.ImportFromFolderAsync(_root, ["bin"]);

        var game = Assert.Single(result);
        Assert.EndsWith(".bin", game.Files[0].Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ImportFromFolderAsync_OnLinuxKeepsCaseDistinctCuePayloadPath()
    {
        Directory.CreateDirectory(_root);
        WriteFile("Game.cue", "FILE \"Track.bin\" BINARY\n");
        WriteFile("Track.bin");
        WriteFile("track.bin");

        var result = await _service.ImportFromFolderAsync(_root, ["cue", "bin"]);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, item => item.Files.Single().Path.EndsWith("Game.cue", StringComparison.Ordinal));
        Assert.Contains(result, item => item.Files.Single().Path.EndsWith("track.bin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportFromFolderAsync_ReportsScannedAndMatchingFileCounts()
    {
        Directory.CreateDirectory(_root);
        WriteFile("Game.rom");
        WriteFile("Manual.pdf");
        WriteFile("Notes.txt");
        var progress = new RecordingProgress();

        var result = await _service.ImportFromFolderAsync(_root, ["rom"], progress);

        Assert.Single(result);
        var scan = progress.Values.Last(value => value.Stage == FolderImportStage.ScanningFiles);
        Assert.Equal(3, scan.FilesScanned);
        Assert.Equal(1, scan.MatchingFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportFromFolderAsync_CanCancelDuringFolderScan(bool includeWithoutExtension)
    {
        Directory.CreateDirectory(_root);
        WriteFile("Game.rom");
        WriteFile("Other.rom");
        using var cancellation = new CancellationTokenSource();
        var progress = new CancelOnFirstProgress(cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.ImportFromFolderAsync(_root, ["rom"], progress, cancellation.Token, includeWithoutExtension));
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc")]
    private static extern uint geteuid();

    private void WriteFile(string relativePath, string content = "data")
    {
        File.WriteAllText(Path.Combine(_root, relativePath), content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class RecordingProgress : IProgress<FolderImportProgress>
    {
        public List<FolderImportProgress> Values { get; } = new();

        public void Report(FolderImportProgress value) => Values.Add(value);
    }

    private sealed class CancelOnFirstProgress(CancellationTokenSource cancellation)
        : IProgress<FolderImportProgress>
    {
        public void Report(FolderImportProgress value)
        {
            if (value.Stage == FolderImportStage.ScanningFiles)
                cancellation.Cancel();
        }
    }
}
