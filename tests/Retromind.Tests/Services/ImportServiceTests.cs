using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Retromind.Services;
using Xunit.Abstractions;

namespace Retromind.Tests.Services;

public sealed class ImportServiceTests(ITestOutputHelper output) : IDisposable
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
    public async Task ImportFromFolderAsync_OptInSkipsExtensionlessSpecialFiles()
    {
        Directory.CreateDirectory(_root);
        WriteFile("Ordinary");
        Assert.Equal(0, MakeFifo(Path.Combine(_root, "Pipe"), 0x180)); // 0600
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(_root, "Socket")));

        var result = await _service.ImportFromFolderAsync(_root, ["cue"], includeFilesWithoutExtension: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Path.Combine(_root, "Ordinary"), Assert.Single(Assert.Single(result).Files).Path);
    }

    public static IEnumerable<object[]> PipeCases()
    {
        foreach (var includeBare in new[] { false, true })
        foreach (var link in new[] { false, true })
        {
            foreach (var name in new[] { "a.cue", "a.CUE" })
            {
                yield return [includeBare, link, name, "alone"];
                yield return [includeBare, link, name, "writer"];
            }
            yield return [includeBare, link, "a.cue", "replace"];
        }
    }

    [Theory]
    [MemberData(nameof(PipeCases))]
    public async Task CuePipe_NeverNeedsAWriterOrBecomesMedia(bool includeBare, bool link, string name, string scenario)
    {
        // A regression can block in open(2) before the cancellation token is checked.
        // Own the entire reader/writer process and reap it even on a failed assertion.
        Directory.CreateDirectory(_root);
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(ImportServiceTests).Assembly.Location, "--folder-import-pipe",
                _root, name, includeBare.ToString(), link.ToString(), scenario },
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var log = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            output.WriteLine(await log);
            output.WriteLine(await errors);
            output.WriteLine($"probe exit={child.ExitCode}");
        }
        Assert.Equal(0, child.ExitCode);
    }

    internal static async Task<int> RunPipeProbeAsync(string[] args)
    {
        var path = Path.Combine(args[1], args[2]);
        var target = bool.Parse(args[4]) ? Path.Combine(args[1], ".pipe") : path;
        if (target != path) File.CreateSymbolicLink(path, ".pipe");
        var replace = args[5] == "replace";
        if (replace) File.WriteAllText(target, "");
        else Assert.Equal(0, MakeFifo(target, 0x180));

        var swapped = false;
        var progress = new RecordingProgress(value =>
        {
            if (!replace || swapped || value.Stage != FolderImportStage.ScanningFiles || value.MatchingFileCount != 1)
                return;
            File.Delete(target);
            swapped = MakeFifo(target, 0x180) == 0;
        });
        using var cancellation = new CancellationTokenSource();
        var scan = new ImportService().ImportFromFolderAsync(args[1], ["cue"], progress, cancellation.Token,
            bool.Parse(args[3]));
        var writer = args[5] == "writer";
        var timeout = Stopwatch.StartNew();
        var connected = false;
        var pending = false;
        if (writer)
        {
            do
            {
                using var handle = OpenWriter(target, 0x80000 | 0x800 | 1); // CLOEXEC | NONBLOCK | WRONLY
                if (!handle.IsInvalid)
                {
                    connected = true;
                    await Task.Delay(100);
                    cancellation.Cancel();
                    await Task.Delay(250);
                    pending = !scan.IsCompleted;
                    break; // EOF releases a reader stuck in ReadLine.
                }
                Assert.Equal(6, Marshal.GetLastPInvokeError()); // ENXIO: no reader
                if (scan.IsCompleted) break;
                await Task.Delay(10);
            } while (timeout.Elapsed < TimeSpan.FromSeconds(2));
        }

        await Task.WhenAny(scan, Task.Delay(TimeSpan.FromSeconds(2)));
        var hits = scan.IsCompletedSuccessfully ? (await scan).Count : -1;
        Console.WriteLine($"pipe connected={connected} pending250={pending} status={scan.Status} hits={hits} swapped={swapped}");
        if (connected || hits != 0 || replace != swapped) return 1;
        Assert.Equal(0, progress.Values.Last().MatchingFileCount);
        if (!replace)
        {
            Assert.All(progress.Values, value => Assert.Equal(0, value.MatchingFileCount));
            Assert.DoesNotContain(progress.Values, value => value.Stage == FolderImportStage.ReadingCueFiles);
        }
        return 0;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedFolder_CountsOnlyRegularMatchesAndPreservesSelectedPaths(bool includeBare)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".targets"));
        WriteFile(".targets/Inside.rom");
        Directory.CreateSymbolicLink(Path.Combine(_root, "Alias"), ".targets");
        WriteFile("Game.ROM");
        WriteFile("Bare");
        WriteFile("Other.txt");
        File.CreateSymbolicLink(Path.Combine(_root, "Broken.cue"), "missing");
        File.CreateSymbolicLink(Path.Combine(_root, "Link.rom"), "Game.ROM");
        Assert.Equal(0, MakeFifo(Path.Combine(_root, "Pipe.rom"), 0x180));
        File.CreateSymbolicLink(Path.Combine(_root, "Follow.rom"), "Pipe.rom");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(_root, "Socket.rom")));
        var progress = new RecordingProgress();

        var items = await _service.ImportFromFolderAsync(_root, ["rom", ".cue"], progress,
            includeFilesWithoutExtension: includeBare);

        var expected = new List<string> { "Game.ROM", "Alias/Inside.rom", "Link.rom" };
        if (includeBare) expected.Insert(0, "Bare");
        var scan = progress.Values.Last(p => p.Stage == FolderImportStage.ScanningFiles);
        Assert.Equal(includeBare ? 9 : 8, scan.FilesScanned);
        Assert.Equal(expected.Count, scan.MatchingFileCount);
        Assert.DoesNotContain(progress.Values, p => p.Stage == FolderImportStage.ReadingCueFiles);
        Assert.Equal(expected.Select(name => Path.Combine(_root, name)), items.Select(i => Assert.Single(i.Files).Path));
        Assert.Equal(expected.Count, progress.Values.Last().CompletedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedCues_ResolveRelativeToTheLinkAndGroupInDiscOrder(bool includeBare)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".targets"));
        WriteFile(".targets/descriptor", "file \"Data.BIN\" BINARY\n");
        File.CreateSymbolicLink(Path.Combine(_root, "Game (Disc 2).CUE"), ".targets/descriptor");
        WriteFile("Game (Disc 1).cue", "FILE First.img BINARY\n");
        WriteFile("First.img");
        WriteFile("Data.BIN");
        WriteFile("data.bin");
        WriteFile("Spare.IMG");
        var progress = new RecordingProgress();

        var items = await _service.ImportFromFolderAsync(_root, ["CUE", "bin", "img"], progress,
            includeFilesWithoutExtension: includeBare);

        Assert.Equal(["data", "Game", "Spare"], items.Select(i => i.Title));
        Assert.Equal([1, 2], items[1].Files.Select(f => f.Index));
        Assert.Equal(["Game (Disc 1).cue", "Game (Disc 2).CUE"], items[1].Files.Select(f => Path.GetFileName(f.Path)));
        Assert.Equal(6, progress.Values.Last(p => p.Stage == FolderImportStage.ScanningFiles).MatchingFileCount);
        Assert.Equal([1, 2], progress.Values.Where(p => p.Stage == FolderImportStage.ReadingCueFiles)
            .Select(p => p.CompletedCount));

        var tracks = await _service.ImportFromFolderAsync(_root, ["bin", "img"], includeFilesWithoutExtension: includeBare);
        Assert.Equal(["Data.BIN", "data.bin", "First.img", "Spare.IMG"],
            tracks.Select(i => Path.GetFileName(Assert.Single(i.Files).Path)));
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
        var progress = new RecordingProgress(value =>
        {
            if (value.Stage == FolderImportStage.ScanningFiles && value.FilesScanned == 1)
                cancellation.Cancel();
        });

        var scan = _service.ImportFromFolderAsync(_root, ["rom"], progress, cancellation.Token, includeWithoutExtension);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.True(scan.IsCanceled);
        Assert.Equal(1, Assert.Single(progress.Values).MatchingFileCount);
        var retry = await _service.ImportFromFolderAsync(_root, ["rom"], includeFilesWithoutExtension: includeWithoutExtension);
        Assert.Equal(["Game", "Other"], retry.Select(i => i.Title));
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern SafeFileHandle OpenWriter([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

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

    private sealed class RecordingProgress(Action<FolderImportProgress>? callback = null) : IProgress<FolderImportProgress>
    {
        public List<FolderImportProgress> Values { get; } = new();

        public void Report(FolderImportProgress value)
        {
            Values.Add(value);
            callback?.Invoke(value);
        }
    }
}
