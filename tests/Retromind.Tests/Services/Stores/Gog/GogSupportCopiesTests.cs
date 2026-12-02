using System.Security.Cryptography;
using System.Text;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogSupportCopiesTests
{
    [Theory]
    [InlineData("patch", "addition", 2, null)]
    [InlineData("other", "addition", 0, "game.dll")]
    [InlineData("patch", null, 1, "extra.dll")]
    [InlineData("stock", "addition", 0, "game.dll")]
    [InlineData(null, "patch", 0, "game.dll")]
    public async Task Inno_ValidatesRequiredReplacementAndNewFileAtTheirExactDestinations(
        string? dll, string? extra, int verified, string? failure)
    {
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        if (dll != null)
            temp.CreateFile("game/game.dll", dll);
        if (extra != null)
            temp.CreateFile("game/extra.dll", extra);
        var list = new GogInnoFileList();
        Add(list, "english", ("game.dll", "stock"), ("__support/patch/game.dll", "patch"),
            ("__support/patch/extra.dll", "addition"));
        list.SupportCopies = Script(Copy("{supportDir}/patch", "{app}", "folder"));
        var log = Log(temp, "game.dll", "__support/patch/game.dll", "__support/patch/extra.dll");

        var result = await list.ValidateAsync(target, @"Z:\game", log, default);

        Assert.Equal(2, result.Total);
        Assert.Equal(verified, result.Replacements);
        Assert.Equal(failure == null, result.Complete);
        if (failure != null)
        {
            Assert.Contains(failure, result.Failure);
            Assert.Contains("stopped", result.Describe());
            Assert.Equal(1, result.Missing + result.Mismatched);
        }
        else
        {
            Assert.Null(result.Failure);
            Assert.Equal(2, result.Checked);
        }
    }

    [Theory]
    [InlineData("english", "english patch", true, 1)]
    [InlineData("german", "original", true, 0)]
    [InlineData(null, "english patch", false, 0)]
    [InlineData(null, "original", false, 0)]
    public async Task Inno_UsesLanguageEvidenceInsteadOfAcceptingAnyReplacement(
        string? selectedLanguage, string contents, bool complete, int replacements)
    {
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        temp.CreateFile("game/game.dll", contents);
        var list = new GogInnoFileList();
        foreach (var language in new[] { "english", "german" })
            Add(list, language, ("game.dll", "original"), ("__support/patch.dll", "english patch"),
                ($"__support/{language}.dat", "language marker"));
        list.SupportCopies = Script(Copy("{supportDir}/patch.dll", "{app}/game.dll", "file", language: "en-US"));
        var evidence = new List<string> { "game.dll", "__support/patch.dll" };
        if (selectedLanguage != null)
            evidence.Add($"__support/{selectedLanguage}.dat");

        var result = await list.ValidateAsync(target, @"Z:\game", Log(temp, [.. evidence]), default);

        Assert.Null(result.Failure);
        Assert.Equal(complete, result.Complete);
        Assert.Equal(replacements, result.Replacements);
    }

    [Theory]
    [InlineData(true, "second", true)]
    [InlineData(false, "first", true)]
    [InlineData(true, "first", false)]
    public async Task Inno_AppliesProvenCopiesInOrderAndHonorsOverwrite(bool overwrite, string contents, bool success)
    {
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        temp.CreateFile("game/game.dll", contents);
        var list = new GogInnoFileList();
        Add(list, "", ("game.dll", "original"), ("__support/first.dll", "first"),
            ("__support/second.dll", "second"));
        list.SupportCopies = Script(Copy("{supportDir}/first.dll", "{app}/game.dll", "file"),
            Copy("{supportDir}/second.dll", "{app}/game.dll", "file", overwrite));

        var result = await list.ValidateAsync(target, @"Z:\game",
            Log(temp, "game.dll", "__support/first.dll", "__support/second.dll"), default);

        Assert.Equal(success, result.Complete);
        Assert.Equal(success, result.Failure == null);
    }

    [Theory]
    [InlineData("{supportDir}/../file", "{app}/game.dll", null)]
    [InlineData("{supportDir}/file", "{app}/../game.dll", null)]
    [InlineData("C:/some/file", "{app}/game.dll", null)]
    [InlineData("{supportDir}/file", "C:/game.dll", null)]
    [InlineData("{supportDir}/file", "{app}/game.dll", ", \"conditions\": {\"windows\": true}")]
    public async Task Inno_UninterpretableCopyDoesNotHideAnOrdinaryRequiredFileError(
        string source, string destination, string? extraCondition)
    {
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        var file = temp.CreateFile("game/game.dll", "original");
        var list = new GogInnoFileList();
        Add(list, "english", ("game.dll", "original"), ("__support/file", "modified"));
        list.SupportCopies = Script(Copy(source, destination, "file", condition: extraCondition));
        var log = Log(temp, "game.dll", "__support/file");

        var result = await list.ValidateAsync(target, @"Z:\game", log, default);
        Assert.False(result.Complete);
        Assert.Null(result.Failure);
        Assert.True(result.Uncertain);
        File.WriteAllText(file, "modified");
        result = await list.ValidateAsync(target, @"Z:\game", log, default);
        Assert.Contains("wrong size or checksum", result.Failure);
    }

    [Fact]
    public async Task Inno_UnsupportedActionsAndIncompleteAttemptEvidenceCannotProduceVerifiedState()
    {
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        temp.CreateFile("game/game.dll", "original");
        var list = new GogInnoFileList();
        Add(list, "english", ("game.dll", "original"), ("__support/file", "modified"));
        list.SupportCopies = Script("""{"name":"launch helper","languages":["*"],"install":{"action":"Execute"}}""");
        var result = await list.ValidateAsync(target, @"Z:\game", Log(temp, "game.dll"), default);
        Assert.Equal(1, result.Direct);
        Assert.False(result.Complete);
        Assert.Null(result.Failure);

        list.SupportCopies = Script(Copy("{supportDir}/file", "{app}/game.dll", "file"));
        result = await list.ValidateAsync(target, @"Z:\game", Log(temp, "game.dll"), default);
        Assert.Equal(0, result.Replacements);
        Assert.False(result.Complete);
        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task Inno_RejectsMandatoryCopyThroughASymbolicLink()
    {
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        var outside = temp.CreateFile("elsewhere/game.dll", "patch");
        File.CreateSymbolicLink(Path.Combine(target, "game.dll"), outside);
        var list = new GogInnoFileList();
        Add(list, "", ("game.dll", "original"), ("__support/file.dll", "patch"));
        list.SupportCopies = Script(Copy("{supportDir}/file.dll", "{app}/game.dll", "file"));

        var result = await list.ValidateAsync(target, @"Z:\game", Log(temp, "game.dll", "__support/file.dll"), default);

        Assert.Equal(1, result.Missing);
        Assert.Equal(0, result.Replacements);
        Assert.Equal("patch", File.ReadAllText(outside));
    }

    [Theory]
    [InlineData("replacement", "direct", true)]
    [InlineData("original", "direct", false)]
    [InlineData("replacement", "broken", false)]
    public async Task HashDb_UsesTheSameReplacementProofAndStillChecksOrdinaryFiles(
        string replacement, string ordinary, bool success)
    {
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        temp.CreateFile("game/game.dll", replacement);
        temp.CreateFile("game/ordinary.exe", ordinary);
        temp.CreateFile("game/extra.dll", "added");
        using var data = new MemoryStream(GogPackageHashDbTests.BuildHashDb("goggame-123.hashdb",
            ("game.dll", "original"), ("ordinary.exe", "direct")));
        var manifest = GogPackageHashDb.Read(data, "goggame-123.hashdb",
            new Dictionary<string, long> { ["game.dll"] = 8, ["ordinary.exe"] = 6 })!;
        var list = new GogInnoFileList();
        Add(list, "", ("game.dll", "original"), ("ordinary.exe", "direct"),
            ("__support/patch/game.dll", "replacement"), ("__support/patch/extra.dll", "added"));
        list.SupportCopies = Script(Copy("{supportDir}/patch", "{app}", "folder"));
        var log = Log(temp, "game.dll", "ordinary.exe", "__support/patch/game.dll", "__support/patch/extra.dll");
        var plan = list.ResolveSupport(GogInnoFileList.ReadInstalledDestinations(@"Z:\game", log, default),
            manifest.Paths, default);

        var result = await manifest.VerifyAsync(target, new Dictionary<string, GogPackageHashDb.FileStamp>(),
            verifyAllHashes: true, plan, default);

        Assert.Equal(success, result.Complete);
        Assert.Equal(success, result.Failure == null);
        if (success)
        {
            Assert.Equal(2, result.Replacements);
            Assert.Equal(1, result.Direct);
        }
    }

    [Fact]
    public async Task CancellationAndLimitsKeepVerificationBounded()
    {
        using var oversized = new MemoryStream(new byte[GogSupportCopies.MaximumScriptBytes + 1]);
        Assert.True(GogSupportCopies.Read(oversized, "123", default).Uncertain);
        var action = Copy("{supportDir}/a", "{app}/b", "file");
        Assert.True(Script(Enumerable.Repeat(action, 129).ToArray()).Uncertain);
        using var duplicate = new MemoryStream("""{"productId":"123","productId":"123","actions":[]}"""u8.ToArray());
        Assert.True(GogSupportCopies.Read(duplicate, "123", default).Uncertain);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => GogSupportCopies.Read(oversized, "123", cancellation.Token));
        var list = new GogInnoFileList { SupportCopies = Script(action) };
        Add(list, "english", ("b", "old"), ("__support/a", "new"));
        using var temp = new TemporaryDirectory();
        var log = Log(temp, "b", "__support/a");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            list.ValidateAsync(temp.RootPath, @"Z:\game", log, cancellation.Token));
    }

    private static GogSupportCopies Script(params string[] actions)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            $$"""{"productId":"123","actions":[{{string.Join(',', actions)}}]}"""));
        return GogSupportCopies.Read(stream, "123", default);
    }

    private static string Copy(string source, string target, string type, bool overwrite = true,
        string language = "*", string? condition = null) =>
        $$"""
        { "name": "copy", "languages": ["{{language}}"], "install": { "action": "supportData",
          "arguments": { "source": "{{source}}", "target": "{{target}}", "type": "{{type}}",
                         "overwrite": {{(overwrite ? "true" : "false")}}{{condition}} } } }
        """;

    private static void Add(GogInnoFileList list, string language, params (string Path, string Content)[] entries)
    {
        var lines = entries.Select(entry =>
        {
            var bytes = Encoding.UTF8.GetBytes(entry.Content);
            return $"{bytes.Length} SHA-1 {Convert.ToHexString(SHA1.HashData(bytes))} {{app}}/{entry.Path}";
        });
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        list.AddLanguage(reader, "goggame-123.hashdb", language);
    }

    private static string Log(TemporaryDirectory temp, params string[] paths)
    {
        var lines = paths.Prepend("goggame-123.script").Select(path => $"""
            2026-12-02 18:31:33.064   -- File entry --
            2026-12-02 18:31:33.064   Dest filename: Z:\game\{path.Replace('/', '\\')}
            2026-12-02 18:31:33.064   Successfully installed the file.
            """);
        return temp.CreateFile("setup.log", string.Join('\n', lines));
    }
}
