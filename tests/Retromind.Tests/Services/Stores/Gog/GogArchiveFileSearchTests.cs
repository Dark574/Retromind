using System.Collections.Immutable;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28K12_ReservedItchArchiveNeverAppearsAsAFreeFile(bool published)
    {
        using var root = new TemporaryDirectory();
        var settings = GameArchiveConfiguration.Confirm(new(), root.GetPath("Archive"), root.RootPath, false);
        var itch = new ItchArchiveStore(root.RootPath);
        var target = itch.Current(settings);
        var plan = ItchArchiveStoreTests.F26Plan(target, 90, 5);
        var job = ItchArchiveStoreTests.Order(plan);
        var work = StoreDirectoryDeletionHelper.CaptureDirectory(root.CreateDirectory("paused"));
        ItchArchiveStoreTests.CreateZip(work.Path, "queued payload");
        using (var input = ItchPackageFile.Open(work, "package"))
        {
            var package = await input.HashAsync(null, null, default);
            Action stop = () => throw new IOException("Simulated interruption");
            await Assert.ThrowsAsync<IOException>(() => itch.PublishAsync(job, input, package, settings, default,
                beforePublish: published ? null : stop, afterPublish: published ? stop : null));
        }
        var archive = root.GetPath("Archive/itch.io");
        var reservation = Path.Combine(archive, $".pending-{job.Id:N}.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(reservation));
        var packagePath = Path.Combine(archive, document.RootElement.GetProperty("Receipt").GetProperty("PackagePath").GetString()!);
        Assert.Equal(published, File.Exists(packagePath));
        var free = root.CreateFile("Archive/itch.io/.pending-unrelated.zip", "unrelated file");
        var invalidReservation = root.CreateFile($"Archive/itch.io/.pending-{Guid.NewGuid():N}.json", "not an archive reservation");
        var search = new ArchiveFileSearch(root.RootPath, new());
        using var monitor = new GogArchiveManifestTests.OpenMonitor(published ? [packagePath] : [free]);
        var result = await search.SearchAsync(settings, null, default);
        Assert.DoesNotContain(result.Hits, hit => Absolute(hit) == packagePath || Absolute(hit) == reservation);
        Assert.Contains(result.Hits, hit => Absolute(hit) == free);
        Assert.Contains(result.Hits, hit => Absolute(hit) == invalidReservation);
        Assert.Equal(0, monitor.CountOpens()[published ? packagePath : free]);
        if (published)
        {
            var other = ItchArchiveStoreTests.ImportPlan(root, target, packagePath);
            var importer = ItchArchiveStoreTests.Order(other) with { StoreGameId = "3" };
            using var input = other.LocalSource!.Open(root.RootPath);
            var package = await input.HashAsync(null, null, default);
            var failure = await Assert.ThrowsAsync<ItchException>(() => itch.PublishAsync(importer, input, package, settings, default));
            Assert.Equal(ItchFailure.ArchiveChanged, failure.Failure);
        }
        Assert.NotNull(await itch.RecoverAsync(job, settings, default));
        Assert.Single(itch.Browse(settings).Packages);
        Assert.False(File.Exists(reservation));
        Assert.DoesNotContain((await search.SearchAsync(settings, null, default)).Hits, hit => Absolute(hit) == packagePath);

        static string Absolute(ArchiveFileSearchHit hit) => Path.Combine(hit.Root, hit.Path);
    }

    [Fact]
    public async Task F28I02_FindsUnknownFilesAcrossAllProvidersWithoutOpeningPayloads()
    {
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = GameArchiveConfiguration.Confirm(new(), "Archive", root.RootPath, true);
        using var fixture = new Fixture(root: root, confirmed: settings, enableCleanup: false);
        var gog = await fixture.Publish("11", "1.1.0.7822", "fixture", binParts: 2,
            installerFileName: "darkest-dawn-1.1.0.7822-setup.exe");
        var folder = Path.Combine("Archive", "GOG", gog.SourceDirectory);
        var large = root.CreateFile(Path.Combine(folder, "darkest-dawn-setup.zip"));
        const long size = 3_543_138_563;
        using (var stream = File.OpenWrite(large)) stream.SetLength(size);
        var extra = new[]
        {
            root.CreateFile("Archive/readme"),
            root.CreateFile("Archive/.notes.json"),
            root.CreateFile("Archive/Other/tree/disk.iso"),
            root.CreateFile("Archive/Other/tree/unpacked.rar"),
            root.CreateFile("Archive/Other/elsewhere/disk.iso"),
            root.CreateFile("Archive/itch.io/manually-copied.7z"),
            root.CreateFile("Archive/Lokal/copy/extra.tiz"),
            root.CreateFile(Path.Combine(folder, "additional.bin"))
        };
        var local = new LocalArchiveStore(root.RootPath, sharedSettings: settings);
        var installer = LocalGameInstallerTests.MakePe(root, "Archive/Lokal/Game/setup.exe");
        var data = root.CreateFile("Archive/Lokal/Game/extra.dat");
        await local.ImportAsync(new(await local.InspectAsync(installer), await local.InspectCompanionsAsync([data]),
            null, "Fixture", LocalArchivePackageType.MainGame, "Fixture", "1", "en", true));
        var itch = new ItchArchiveStore(root.RootPath);
        var upload = await ItchArchiveStoreTests.F26Publish(root, itch, settings,
            ItchArchiveStoreTests.F26Plan(itch.Current(settings), 90, 5), "fixture");
        var itchFile = root.GetPath("Archive", "itch.io", upload.Receipt.PackagePath);
        var installerPaths = gog.Files.Select(file => root.GetPath(folder, file.RelativePath));
        using var monitor = new GogArchiveManifestTests.OpenMonitor(installerPaths.Concat(extra).Concat([large, itchFile, installer, data]));
        var search = new ArchiveFileSearch(root.RootPath, fixture.Store);
        var results = await search.SearchAsync(settings, null, default);

        Assert.Empty(results.Issues);
        Assert.Equal(9, results.Hits.Count);
        Assert.Equal(size, Assert.Single(results.Hits, hit => hit.Path.EndsWith("darkest-dawn-setup.zip")).Stamp.Size);
        Assert.Equal(2, results.Hits.Count(hit => Path.GetFileName(hit.Path) == "disk.iso"));
        Assert.All(results.Hits, hit => Assert.Equal(ArchiveFileSearchFinding.Unrecorded, hit.Finding));
        Assert.False(monitor.HasActivity());
        var result = Assert.Single(results.Hits, hit => hit.Path == "readme");
        Assert.Equal(root.GetPath("Archive"), ArchiveFileSearch.VerifiedParent(result));
        File.AppendAllText(root.GetPath("Archive/readme"), "changed");
        Assert.Null(ArchiveFileSearch.VerifiedParent(result));

        var zip = root.GetPath("Archive/Lokal/Game/installer.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            archive.CreateEntryFromFile(installer, "installer.exe");
        File.Copy(zip, root.GetPath("Archive/Other/installer.zip"));
        await local.ImportAsync(new(await local.InspectAsync(zip), [], null, "Zipped", LocalArchivePackageType.MainGame,
            "Zipped", "1", "en", true));
        var repeat = await search.SearchAsync(settings, null, default);
        Assert.Equal("Other/installer.zip", Assert.Single(repeat.Hits, hit => hit.Path.EndsWith("installer.zip")).DisplayPath);
    }

    [Fact]
    public async Task F28I02_HistoricalScopeKeepsIgnoresAndReportsUnreadableAndChangedMetadata()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(root: root, enableCleanup: false, recordChecks: true);
        var old = await fixture.Publish("11", "1", "fixture", installerFileName: "registered.exe");
        var ignored = root.CreateFile(Path.Combine("Archive", old.SourceDirectory, "ignored.exe"));
        var extra = root.CreateFile(Path.Combine("Archive", old.SourceDirectory, "elsewhere.zip"));
        root.CreateFile("outside/setup.exe");
        File.CreateSymbolicLink(root.GetPath("Archive/escape.exe"), root.GetPath("outside/setup.exe"));
        Directory.CreateSymbolicLink(root.GetPath("Archive/escape-dir"), root.GetPath("outside"));
        var manifest = (await fixture.Store.LoadAsync(fixture.Settings)).Document!;
        var manifestPath = root.GetPath("Archive", GogArchiveManifest.FileName);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest with
        {
            IgnoredImports = [new(old.SourceDirectory, ImmutableArray.Create(Path.GetFileName(ignored)))]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        var snapshot = fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true);
        Assert.NotNull(snapshot.Observation);
        fixture.Checks.RecordLocal(snapshot);
        var search = new ArchiveFileSearch(root.RootPath, fixture.Store);
        var result = await search.SearchAsync(fixture.Settings, null, default);
        Assert.Equal(ArchiveFileSearchFinding.Ignored, Assert.Single(result.Hits, hit => Path.GetFileName(hit.Path) == "ignored.exe").Finding);
        Assert.Equal(ArchiveFileSearchFinding.Unrecorded, Assert.Single(result.Hits, hit => Path.GetFileName(hit.Path) == "elsewhere.zip").Finding);
        Assert.Contains(result.Issues, issue => issue.Path == "GOG/escape-dir" && issue.Limit == ArchiveFileSearchLimit.Unsafe);
        Assert.DoesNotContain(result.Hits, hit => hit.DisplayPath.Contains("escape", StringComparison.Ordinal));
        var denied = root.CreateDirectory("Archive", "no-read");
        root.CreateFile("Archive/no-read/secret.7z");
        File.SetUnixFileMode(denied, UnixFileMode.UserExecute);
        try
        {
            var unavailable = await search.SearchAsync(fixture.Settings, null, default);
            Assert.Contains(unavailable.Issues, issue => issue.Path == "GOG/no-read");
            Assert.DoesNotContain(unavailable.Hits, hit => hit.Path.EndsWith("secret.7z"));
        }
        finally { File.SetUnixFileMode(denied, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        File.AppendAllText(ignored, "different");
        Assert.Contains((await search.SearchAsync(fixture.Settings, null, default)).Hits,
            hit => hit.Finding == ArchiveFileSearchFinding.Changed && hit.Path.EndsWith("ignored.exe"));
        File.AppendAllText(fixture.PartPath(old), "different");
        Assert.Contains((await search.SearchAsync(fixture.Settings, null, default)).Hits,
            hit => hit.Finding == ArchiveFileSearchFinding.Changed && hit.Path.EndsWith("registered.exe"));
        File.Delete(manifestPath);
        Assert.Empty((await search.SearchAsync(fixture.Settings, null, default)).Hits);
        Assert.True(File.Exists(extra));
        Assert.Empty((await search.SearchAsync(fixture.Settings with { GogArchiveIdentity = null }, null, default)).Hits);
    }

    [Fact]
    public async Task F28I02_FreshEmptyArchiveAndRepeatAfterCancellation()
    {
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = GameArchiveConfiguration.Confirm(new(), "Archive", root.RootPath, true);
        var search = new ArchiveFileSearch(root.RootPath, new());
        using var cancel = new CancellationTokenSource();
        var stopped = await search.SearchAsync(settings, new CallbackProgress(_ => cancel.Cancel()), cancel.Token);
        Assert.True(stopped.Cancelled);
        Assert.Empty(stopped.Hits);
        var repeated = await search.SearchAsync(settings, null, default);
        Assert.Empty(repeated.Hits);
        Assert.Empty(repeated.Issues);
        Assert.Empty((await search.SearchAsync(settings with { GameArchiveDisabled = true }, null, default)).Hits);
    }

    [Fact]
    public async Task F28I02_PrivateMount_OmitsNestedMountAndRejectsChangedArchive()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var archive = root.CreateDirectory("Archive");
        var original = root.CreateDirectory("Original");
        var outside = root.CreateDirectory("Outside");
        root.CreateFile("Outside/unrelated.zip");
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, archive);
        DownloadSettings settings;
        var search = new ArchiveFileSearch(root.RootPath, new());
        try
        {
            settings = GameArchiveConfiguration.Confirm(new(), archive, root.RootPath, false);
            var nested = root.CreateDirectory("Archive", "DifferentVolume");
            GogArchiveManifestTests.MountCommand("mount", "--bind", outside, nested);
            try
            {
                var result = await search.SearchAsync(settings, null, default);
                Assert.Empty(result.Hits);
                Assert.Contains(result.Issues, issue => issue.Path == "DifferentVolume" && issue.Limit == ArchiveFileSearchLimit.Unsafe);
            }
            finally { GogArchiveManifestTests.MountCommand("umount", nested); }
        }
        finally { GogArchiveManifestTests.MountCommand("umount", archive); }
        Assert.Empty((await search.SearchAsync(settings, null, default)).Hits);
        Assert.NotEmpty((await search.SearchAsync(settings, null, default)).Issues);
    }

    private sealed class CallbackProgress(Action<ArchiveFileSearchProgress> report) : IProgress<ArchiveFileSearchProgress>
    {
        public void Report(ArchiveFileSearchProgress value) => report(value);
    }
}
