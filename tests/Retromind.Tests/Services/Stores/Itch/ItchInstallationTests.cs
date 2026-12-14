using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchInstallationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishesVerifiedPackageAndRecoversAfterLibraryMove(bool tar)
    {
        using var temp = new TemporaryDirectory();
        var original = temp.CreateDirectory("original");
        Directory.CreateDirectory(Path.Combine(original, "Library"));
        var upload = new ItchUpload(201, tar ? null : 901, tar ? "package.tar.gz" : "package.zip", 0, "test",
            true, false, ItchUploadStatus.Ready);
        var plan = ItchDownloadPlan.Create(original, new(42, Guid.NewGuid(), upload, "linux"), null);
        var job = new DownloadJob(Guid.NewGuid(), "item", DownloadStore.Itch, DownloadKind.Installation, "", false, false,
            false, DownloadState.Installing, Platform: "linux", StoreGameId: "101", Itch: plan);
        Assert.True(DownloadQueueStore.IsValid(job));
        var install = new ItchInstallation(original, job);
        var root = install.Target();
        var work = await install.OpenWorkAsync(root, CancellationToken.None);
        var source = Path.Combine(work.Path, "package");

        if (tar)
        {
            using var file = File.Create(source);
            using var gzip = new GZipStream(file, CompressionMode.Compress);
            using var writer = new TarWriter(gzip);
            AddTarFile(writer, ".itch.toml", "[[actions]]\npath = \"game/start.sh\"\nargs = [\"hello world\"]\n");
            AddTarFile(writer, "game/start.sh", "#!/bin/sh\nprintf '%s' \"$1\"\n");
        }
        else
        {
            using var archive = ZipFile.Open(source, ZipArchiveMode.Create);
            AddZipFile(archive, ".itch.toml", "[[actions]]\npath = \"game/start.sh\"\nargs = [\"hello world\"]\n");
            AddZipFile(archive, "game/start.sh", "#!/bin/sh\nprintf '%s' \"$1\"\n");
        }

        var bytes = await File.ReadAllBytesAsync(source);
        var package = new ItchLocalPackage(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        using var packageFile = install.OpenPackage(work);
        await packageFile.HashAsync(package, null, CancellationToken.None);
        var candidate = install.Extract(root, work, packageFile, CancellationToken.None);
        Assert.False(Directory.Exists(Path.Combine(root.Path, install.FinalName)));
        var target = Assert.Single(ItchLaunchTarget.Find(candidate.Directory, "linux"));
        var proof = install.Publish(root, candidate, package, target);
        Assert.Equal(package.Sha256, proof.Sha256);

        var moved = temp.GetPath("moved");
        Directory.Move(original, moved);
        var recovery = new ItchInstallation(moved, job);
        var recovered = recovery.Recover(recovery.Target());
        Assert.NotNull(recovered);
        Assert.Equal(job.Id, recovered.Job);
        Assert.Equal(target.Arguments, recovered.Launch.Arguments);
        Assert.Throws<ItchException>(() => install.Target());
        Assert.False(Directory.Exists(original));

        var gameFolder = Path.Combine(moved, recovery.StoredPath);
        var start = new ProcessStartInfo(Path.Combine(gameFolder, recovered.Launch.Path))
        {
            WorkingDirectory = gameFolder,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(Assert.Single(recovered.Launch.Arguments));
        using var game = Process.Start(start)!;
        Assert.Equal("hello world", await game.StandardOutput.ReadToEndAsync());
        await game.WaitForExitAsync();
        Assert.Equal(0, game.ExitCode);

        var foreign = Path.Combine(gameFolder, "save.txt");
        File.WriteAllText(foreign, "keep");
        var another = new ItchInstallation(moved, job with { Id = Guid.NewGuid() });
        var occupied = Assert.Throws<ItchException>(() => another.Recover(another.Target()));
        Assert.Equal(ItchFailure.TargetOccupied, occupied.Failure);
        Assert.Equal("keep", File.ReadAllText(foreign));

        new ItchInstallation(moved, job with { State = DownloadState.Completed, Revision = package.Sha256 }).ReleaseStaging();
        Assert.False(Directory.Exists(Path.Combine(moved, "State", "Downloads", "Itch", job.Id.ToString("N"))));
        Assert.Equal("keep", File.ReadAllText(foreign));
    }

    [Theory]
    [InlineData("../outside", false)]
    [InlineData("C:/escape", false)]
    [InlineData("link", true)]
    [InlineData(".retromind-itch-install.json", false)]
    public void RefusesUnsafeZipEntries(string path, bool link)
    {
        using var temp = new TemporaryDirectory();
        var file = temp.GetPath("fixture.zip");
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Create))
            AddZipFile(archive, path, "fixture", link ? unchecked((int)0xa1ff0000) : 0);
        using var input = File.OpenRead(file);
        var output = StoreDirectoryDeletionHelper.CaptureDirectory(temp.CreateDirectory("output"));
        Assert.Throws<ItchException>(() => ItchPackageExtractor.Extract(input, output, CancellationToken.None));
        Assert.False(File.Exists(temp.GetPath("outside")));
        Assert.Empty(Directory.GetFileSystemEntries(output.Path));
    }

    [Fact]
    public void TruncatedGzipHasNoInstalledFiles()
    {
        using var temp = new TemporaryDirectory();
        var file = temp.GetPath("broken.tar.gz");
        using (var destination = File.Create(file))
        using (var gzip = new GZipStream(destination, CompressionMode.Compress))
        using (var archive = new TarWriter(gzip))
            AddTarFile(archive, "start.sh", "#!/bin/sh\nexit 0\n");
        using var input = File.Open(file, FileMode.Open, FileAccess.ReadWrite);
        input.SetLength(input.Length - 8);
        var output = StoreDirectoryDeletionHelper.CaptureDirectory(temp.CreateDirectory("output"));
        var failure = Record.Exception(() => ItchPackageExtractor.Extract(input, output, CancellationToken.None));
        Assert.True(failure is ItchException or InvalidDataException or EndOfStreamException);
        Assert.Empty(Directory.GetFileSystemEntries(output.Path));
    }

    [Fact]
    public void ChangedVolumeCannotReuseTheJob()
    {
        using var temp = new TemporaryDirectory();
        temp.CreateDirectory("old", "Library");
        var upload = new ItchUpload(201, null, "game.zip", 0, null, true, false, ItchUploadStatus.Ready);
        var plan = ItchDownloadPlan.Create(temp.GetPath("old"), new(42, Guid.NewGuid(), upload, "linux"), null);
        var substitute = temp.CreateDirectory("new", "Library", "itchio");
        Assert.Throws<ItchException>(() => plan.OpenTarget(temp.GetPath("new")));
        Assert.Empty(Directory.GetFileSystemEntries(substitute));
    }

    private static void AddZipFile(ZipArchive zip, string name, string content, int mode = 0)
    {
        var entry = zip.CreateEntry(name);
        entry.ExternalAttributes = mode;
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static void AddTarFile(TarWriter writer, string name, string content)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = stream });
    }
}
