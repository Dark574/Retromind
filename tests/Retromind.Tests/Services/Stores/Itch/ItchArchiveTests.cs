using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchArchiveTests
{
    private static readonly IReadOnlyDictionary<string, string> Fixtures =
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestData", "ItchArchives.json")))!;

    [Theory]
    [InlineData("tar")]
    [InlineData("tbz2")]
    [InlineData("txz")]
    [InlineData("7z")]
    [InlineData("rar4")]
    [InlineData("rar5")]
    public async Task VerifiedNewArchivePublishesAndLaunches(string format)
    {
        using var temp = new TemporaryDirectory();
        Directory.CreateDirectory(temp.GetPath("Library"));
        var plan = ItchDownloadPlan.Create(temp.RootPath, new(42, Guid.NewGuid(), new(201, null, "package", 0, null,
            true, false, ItchUploadStatus.Ready), "linux"), null);
        var job = new DownloadJob(Guid.NewGuid(), "item", DownloadStore.Itch, DownloadKind.Installation, "", false,
            false, false, DownloadState.Installing, Platform: "linux", StoreGameId: "101", Itch: plan);
        var install = new ItchInstallation(temp.RootPath, job);
        var root = install.Target();
        var work = await install.OpenWorkAsync(root, CancellationToken.None);
        var bytes = ReadFixture("valid", format);
        await File.WriteAllBytesAsync(Path.Combine(work.Path, "package"), bytes);
        var proof = new ItchLocalPackage(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        using var source = install.OpenPackage(work);
        await source.HashAsync(proof, null, CancellationToken.None);
        var candidate = install.Extract(root, work, source, CancellationToken.None);
        var target = Assert.Single(ItchLaunchTarget.Find(candidate.Directory, "linux"));
        var finalPath = Path.Combine(root.Path, install.FinalName);
        Assert.False(Directory.Exists(finalPath));
        install.Publish(root, candidate, proof, target);

        var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(finalPath, target.Path))
        {
            WorkingDirectory = finalPath,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var launched = System.Diagnostics.Process.Start(info)!;
        Assert.Equal("native-archive-ok\n", await launched.StandardOutput.ReadToEndAsync());
        await launched.WaitForExitAsync();
        Assert.Equal(0, launched.ExitCode);
    }

    [Theory]
    [InlineData("tar")]
    [InlineData("tbz2")]
    [InlineData("txz")]
    [InlineData("7z")]
    [InlineData("rar4")]
    [InlineData("rar5")]
    public void RefusesTraversalSymlinksAndTruncatedPackages(string format)
    {
        Reject(ReadFixture("traversal", format));
        Reject(ReadFixture("symlink", format));
        var valid = ReadFixture("valid", format);
        Reject(valid[..^1]);
        if (format is "rar4" or "rar5")
        {
            valid[Array.IndexOf(valid, (byte)'#') + 1] ^= 0x01;
            Reject(valid);
        }
        if (format is "tar" or "tbz2" or "txz" or "rar5")
            Reject(ReadFixture("hardlink", format));
        if (format is "tar" or "tbz2" or "txz")
        {
            Reject(ReadFixture("special", format));
            Reject(ReadFixture("bad-tar-end", format));
        }
    }

    [Theory]
    [InlineData("tar")]
    [InlineData("tbz2")]
    [InlineData("txz")]
    public void ACompressorSignatureOrInvalidTarHeaderDoesNotIdentifyAnArchive(string format)
    {
        var valid = ReadFixture("valid", format);
        var other = ReadFixture("not-tar", format);
        Assert.True(ItchPackageExtractor.IsSupportedPrefix(valid, valid.Length));
        Assert.False(ItchPackageExtractor.IsSupportedPrefix(other, other.Length));
        Reject(other);
    }

    private static byte[] ReadFixture(string input, string format)
    {
        if (format != "tar")
            return Convert.FromBase64String(Fixtures[$"{input}.{format}"]);
        using var source = new MemoryStream(Convert.FromBase64String(Fixtures[$"{input}.tar.gz"]));
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var result = new MemoryStream();
        gzip.CopyTo(result);
        return result.ToArray();
    }

    private static void Reject(byte[] bytes)
    {
        using var temp = new TemporaryDirectory();
        var name = temp.GetPath("package");
        File.WriteAllBytes(name, bytes);
        using var archive = File.OpenRead(name);
        var output = StoreDirectoryDeletionHelper.CaptureDirectory(temp.CreateDirectory("output"));
        var error = Record.Exception(() => ItchPackageExtractor.Extract(archive, output, CancellationToken.None));
        Assert.True(error is ItchException { Failure: ItchFailure.InvalidPackage } or EndOfStreamException or InvalidDataException,
            $"Expected invalid archive, got {error}");
        Assert.False(File.Exists(temp.GetPath("outside")));
    }
}
