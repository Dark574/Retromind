using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveFlatPublicationTests
{
    private static readonly string[] WindowsParts = ["setup_2.exe", "setup_2-1.bin", "setup_2-2.bin"];

    [Fact]
    public async Task OriginalNamesAreKeptAndWholeCollidingSetsUseReadableSiblingDirectories()
    {
        using var root = new TemporaryDirectory();
        using var environment = Portable(root.RootPath);
        var settings = await PrepareAsync(root);
        var first = await PublishAsync(root.RootPath, settings, "2", WindowsParts);
        var game = root.GetPath("Offline", "Game");
        Assert.Equal(game, first);
        Assert.All(WindowsParts, name => Assert.True(File.Exists(Path.Combine(game, name))));

        var linux = await PublishAsync(root.RootPath, settings, "2", ["game_2.sh"], "de");
        Assert.Equal(game, linux);
        // Only one name collides. The EXE and both parts must still move together.
        var filenames = new[] { WindowsParts[0], "setup_2-de-1.bin", "setup_2-de-2.bin" };
        var userDirectory = root.CreateDirectory("Offline", "Game", "2 (Windows)");
        root.CreateFile("Offline/Game/2 (Windows)/readme.txt", "foreign");
        var second = await PublishAsync(root.RootPath, settings, "2", filenames, "de");
        Assert.Equal(Path.Combine(game, "2 (Windows - de)"), second);
        Assert.Equal(filenames.Order(), Directory.EnumerateFiles(second).Select(Path.GetFileName).Order());
        Assert.False(File.Exists(Path.Combine(game, filenames[1])));
        Assert.Equal("foreign", File.ReadAllText(Path.Combine(userDirectory, "readme.txt")));
        Assert.Equal(first, await PublishAsync(root.RootPath, settings, "2", WindowsParts));

        var overview = await new GogArchiveManifestStore().LoadOverviewAsync(settings);
        Assert.Empty(overview.Issues);
        Assert.Equal(3, overview.Receipts.Count);
        Assert.Equal(2, overview.Receipts.Count(receipt => receipt.Layout == GogArchivePublicationLayout.Flat));
        Assert.False(Directory.Exists(Path.Combine(game, "Versions")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ProcessExitLeavesPartsUnavailableUntilAnExactRestartCompletes(int visibleParts)
    {
        using var root = new TemporaryDirectory();
        using var environment = Portable(root.RootPath);
        var settings = await PrepareAsync(root);
        var old = await PublishAsync(root.RootPath, settings, "1", ["setup_1.sh"]);
        var unrelated = root.CreateFile("Offline/Game/unknown.sh", "keep");
        Stage(root.RootPath, "2", WindowsParts);

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true };
        foreach (var argument in new[] { typeof(GogArchiveFlatPublicationTests).Assembly.Location,
                     "--gog-flat-publication-probe", root.RootPath, visibleParts.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        try
        {
            Assert.Equal("parts-visible", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        var game = root.GetPath("Offline", "Game");
        var visible = WindowsParts.Select(name => Path.Combine(game, name)).Where(File.Exists)
            .ToDictionary(path => path, LinuxFileSystemHelper.ReadEntryIdentity);
        Assert.Equal(visibleParts, visible.Count);
        if (visibleParts == 1)
            Assert.Equal("setup_2-1.bin", Path.GetFileName(Assert.Single(visible.Keys)));

        var store = new GogArchiveManifestStore();
        var overview = await store.LoadOverviewAsync(settings);
        Assert.Equal("1", Assert.Single(overview.Receipts).VersionLabel);
        Assert.Equal(GogArchiveReceiptProblem.PublicationPending, Assert.Single(overview.Issues).Problem);
        var local = store.CheckLocalInventory(settings, default);
        Assert.Equal(GogArchiveLocalStatus.Partial, local.Status);
        Assert.Contains(local.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.PublicationPending);
        Assert.Equal(Path.GetFileName(unrelated), Path.GetFileName(Assert.Single(local.Findings,
            finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate).Path));
        Assert.Empty(store.DownloadedGenerationDirectories(Destination(settings), Package("2", WindowsParts), default));
        var revision = GogInstallerArchive.GetRevision(Package("2", WindowsParts));
        Assert.False(await store.HasQueuedInstallerAsync(settings, "11", "Game", GogInstallPlatform.Windows, revision, revision));
        var backup = await store.CaptureBackupAsync(settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Partial, backup.Status);
        Assert.DoesNotContain(backup.Data!.Files, file => file.Path.EndsWith(overview.Issues[0].Pending!.FileName, StringComparison.Ordinal));

        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", []);
        await api.SignInAsync();
        var import = await api.Inventory.PreviewImportAsync(store, settings);
        Assert.DoesNotContain(import.Rows, row => row.Installer?.Files.Any(WindowsParts.Contains) == true);
        var copies = new List<string>();
        await PublishAsync(root.RootPath, settings, "2", WindowsParts, staged: true, checkpoint: (step, name) =>
        {
            if (step == GogArchivePublicationStep.CopyFile)
                copies.Add(name);
        });
        Assert.Empty(copies);
        Assert.All(visible, file => Assert.Equal(file.Value, LinuxFileSystemHelper.ReadEntryIdentity(file.Key)));
        Assert.True(File.Exists(Path.Combine(old, "setup_1.sh")));
        Assert.Empty((await store.LoadOverviewAsync(settings)).Issues);
        Assert.Equal(2, (await store.LoadOverviewAsync(settings)).Receipts.Count);
        Assert.Empty(Directory.GetDirectories(game, ".incoming-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedPublicationDoesNotReplaceAnUnexpectedPart(bool replaceMovedPart)
    {
        using var root = new TemporaryDirectory();
        using var environment = Portable(root.RootPath);
        var settings = await PrepareAsync(root);
        await Assert.ThrowsAsync<IOException>(() => PublishAsync(root.RootPath, settings, "2", WindowsParts,
            checkpoint: (step, _) =>
            {
                if (step == GogArchivePublicationStep.PartPublished)
                    throw new IOException("Synthetic interruption after the first part.");
            }));
        var name = WindowsParts[replaceMovedPart ? 1 : 0];
        var foreign = root.GetPath("Offline", "Game", name);
        if (replaceMovedPart)
            File.Move(foreign, root.GetPath("previous-part.bin"));
        File.WriteAllText(foreign, "foreign entry");
        var identity = LinuxFileSystemHelper.ReadEntryIdentity(foreign);

        await Assert.ThrowsAnyAsync<IOException>(() => PublishAsync(root.RootPath, settings, "2", WindowsParts, staged: true));
        Assert.Equal("foreign entry", File.ReadAllText(foreign));
        Assert.Equal(identity, LinuxFileSystemHelper.ReadEntryIdentity(foreign));
        Assert.All(WindowsParts, part => Assert.True(File.Exists(root.GetPath("staging", "2", part))));
        var overview = await new GogArchiveManifestStore().LoadOverviewAsync(settings);
        Assert.Empty(overview.Receipts);
        Assert.Equal(GogArchiveReceiptProblem.PublicationPending, Assert.Single(overview.Issues).Problem);
    }

    [Theory]
    [InlineData(28)]
    [InlineData(30)]
    [InlineData(5)]
    public async Task FailedIntentSyncPreventsAnyMovesEvenOnRepeatedAttempts(int error)
    {
        using var root = new TemporaryDirectory();
        using var environment = Portable(root.RootPath);
        var settings = await PrepareAsync(root);
        var download = Stage(root.RootPath, "2", WindowsParts);
        var package = Package("2", WindowsParts);
        var failures = 0;
        var sourceCopies = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var store = new GogArchiveManifestStore((step, name) =>
            {
                if (step == GogArchiveManifestCheckpoint.BeforeDirectorySync &&
                    name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                {
                    failures++;
                    throw new IOException("Synthetic directory synchronization failure.", error);
                }
            });
            await Assert.ThrowsAnyAsync<IOException>(() => store.PublishDownloadAsync(Destination(settings), package,
                download, null, null, default, checkpoint: (step, _) =>
                {
                    if (step == GogArchivePublicationStep.CopyFile)
                        sourceCopies++;
                    Assert.NotEqual(GogArchivePublicationStep.PartPublished, step);
                }));
            Assert.Equal(attempt + 1, failures);
            Assert.Empty(Directory.GetFiles(root.GetPath("Offline", "Game"), "setup_*"));
            Assert.All(download.DownloadedFiles, file => Assert.True(File.Exists(file)));
        }
        Assert.Equal(WindowsParts.Length, sourceCopies);
        await PublishAsync(root.RootPath, settings, "2", WindowsParts, staged: true);
        Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts);
    }

    [Fact]
    public async Task PrivateMount_PendingPartsResumeOnlyOnTheBoundExt4Volume()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var environment = Portable(root.RootPath);
        var archive = root.CreateDirectory("Offline");
        var backing = root.CreateDirectory("backing");
        var other = root.CreateDirectory("other");
        var spare = root.CreateDirectory("spare");
        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
        var mounted = true;
        try
        {
            var settings = await PrepareAsync(root);
            using (var directory = new LinuxFileSystemHelper.DirectoryHandle(archive, LinuxFileSystemHelper.ReadEntryIdentity(archive)!.Value))
                Assert.NotNull(directory.ReadExtFileSystemBinding());
            await Assert.ThrowsAsync<IOException>(() => PublishAsync(root.RootPath, settings, "2", WindowsParts,
                checkpoint: (step, _) =>
                {
                    if (step == GogArchivePublicationStep.PartPublished)
                        throw new IOException("Synthetic interruption on a private ext4 bind mount.");
                }));
            var moved = Path.Combine(backing, "Game", WindowsParts[1]);
            var before = LinuxFileSystemHelper.ReadEntryIdentity(archive)!.Value;
            var part = LinuxFileSystemHelper.ReadEntryIdentity(moved)!.Value;
            GogArchiveManifestTests.MountCommand("umount", archive);
            mounted = false;
            GogArchiveManifestTests.MountCommand("mount", "--bind", other, archive);
            mounted = true;
            await Assert.ThrowsAnyAsync<IOException>(() => PublishAsync(root.RootPath, settings, "2", WindowsParts, staged: true));
            Assert.Empty(Directory.EnumerateFileSystemEntries(other));
            GogArchiveManifestTests.MountCommand("umount", archive);
            mounted = false;
            GogArchiveManifestTests.MountCommand("mount", "--bind", spare, spare);
            try
            {
                GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
                mounted = true;
            }
            finally { GogArchiveManifestTests.MountCommand("umount", spare); }
            Assert.NotEqual(before.MountId, LinuxFileSystemHelper.ReadEntryIdentity(archive)!.Value.MountId);

            await PublishAsync(root.RootPath, settings, "2", WindowsParts, staged: true);
            Assert.Equal(part, LinuxFileSystemHelper.ReadEntryIdentity(moved));
            Assert.All(WindowsParts, name => Assert.True(File.Exists(Path.Combine(archive, "Game", name))));
        }
        finally
        {
            if (mounted)
                GogArchiveManifestTests.MountCommand("umount", archive);
        }
    }

    [Fact]
    public async Task CopiesAndReadsEachPreparedPartOnceOnNormalPublication()
    {
        using var root = new TemporaryDirectory();
        using var environment = Portable(root.RootPath);
        var settings = await PrepareAsync(root);
        string[] names = [.. WindowsParts, "installer_helper.exe"];
        var staging = Stage(root.RootPath, "2", names);
        var package = Package("2", names);
        var payload = await GogInstallerPayload.CaptureAsync(package, staging.StagingDirectory, default);
        using var sources = new GogArchiveManifestTests.OpenMonitor(staging.DownloadedFiles);
        var destinations = new List<GogArchiveManifestTests.OpenMonitor>();
        var moves = new List<string>();
        try
        {
            await new GogArchiveManifestStore().PublishDownloadAsync(Destination(settings), package,
                staging with { LocalPayload = payload }, null, null, default, checkpoint: (step, name) =>
                {
                    if (step != GogArchivePublicationStep.PartPublished)
                        return;
                    moves.Add(name);
                    destinations.Add(new([root.GetPath("Offline", "Game", name)]));
                });
            Assert.Equal([names[1], names[2], names[3], names[0]], moves);
            Assert.All(sources.CountOpens(), file => Assert.Equal(1, file.Value));
            Assert.All(destinations, monitor => Assert.Equal(1, Assert.Single(monitor.CountOpens()).Value));
            Assert.Empty(Directory.GetDirectories(root.GetPath("Offline", "Game"), ".incoming-*"));
        }
        finally
        {
            foreach (var monitor in destinations)
                monitor.Dispose();
        }
    }

    internal static async Task<int> RunProbeAsync(string[] args)
    {
        var path = args[1];
        using var environment = Portable(path);
        var settings = JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllBytes(Path.Combine(path, "selection.json")))!;
        var limit = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
        var count = 0;
        await PublishAsync(path, settings, "2", WindowsParts, staged: true, checkpoint: (step, _) =>
        {
            if (step == GogArchivePublicationStep.PartPublished && ++count == limit)
            {
                Console.WriteLine("parts-visible");
                Console.Out.Flush();
                Console.ReadLine();
            }
        });
        return 0;
    }

    private static EnvironmentVariableScope Portable(string root) => new(("APPIMAGE", Path.Combine(root, "Retromind.AppImage")));

    private static async Task<DownloadSettings> PrepareAsync(TemporaryDirectory root)
    {
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        var store = new GogArchiveManifestStore();
        root.CreateDirectory("Offline", "Game");
        await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Game", "Game"));
        root.CreateFile("selection.json", JsonSerializer.Serialize(settings));
        return settings;
    }

    private static GogArchiveDestination Destination(DownloadSettings selection) =>
        new(selection, GogArchiveVolume.Validate(selection), new("11", "Game", null), null, "Game");

    private static GogInstallerPackage Package(string version, string[] names, string language = "en") =>
        new("11", Path.GetExtension(names[0]) == ".exe" ? GogInstallPlatform.Windows : GogInstallPlatform.Linux,
            "Game", version, names.Select(name =>
            {
                var bytes = Encoding.UTF8.GetBytes($"{version} {language} {name}");
                return new GogInstallerDownloadFile("", name, bytes.Length)
                    { Checksum = new(bytes.Length, Convert.ToHexString(MD5.HashData(bytes))) };
            }).ToArray()) { Language = language, GroupId = "group" };

    private static GogDownloadedInstallerPackage Stage(string root, string version, string[] names, string language = "en", bool staged = false)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "staging", version)).FullName;
        var files = names.Select(name => Path.Combine(folder, name)).ToArray();
        if (!staged)
            foreach (var file in files)
                File.WriteAllText(file, $"{version} {language} {Path.GetFileName(file)}");
        return new(folder, files[0], files);
    }

    private static Task<string> PublishAsync(string root, DownloadSettings settings, string version, string[] names, string language = "en",
        bool staged = false, Action<GogArchivePublicationStep, string>? checkpoint = null) =>
        new GogArchiveManifestStore().PublishDownloadAsync(Destination(settings), Package(version, names, language),
            Stage(root, version, names, language, staged), null, null, default, checkpoint: checkpoint);
}
