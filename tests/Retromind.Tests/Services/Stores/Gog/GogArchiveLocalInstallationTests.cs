using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveDownloadTests
{
    private const string NativeArchiveInstaller = """
        #!/bin/sh
        # Makeself fixture
        set -eu
        printf '#!/bin/sh\nexit 0\n' > "$1/play.sh"
        chmod +x "$1/play.sh"
        """;

    [Fact]
    public async Task SharedRootPublishesInstallsAndRemovesGogWithoutFurtherProviderAccess()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var api = new Api(["11"], ["11"]);
        const string entry = "setup.sh";
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1.0", api.Part(entry, NativeArchiveInstaller)));
        await api.SignInAsync();
        var settings = Retromind.Services.Stores.GameArchiveConfiguration.Confirm(new(), "Spielearchiv", root.RootPath, true);
        root.CreateDirectory("Spielearchiv/GOG/Game");
        var store = new GogArchiveManifestStore();
        await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Game", "Game"));
        Serve(api, 1, entry, NativeArchiveInstaller);
        var outcome = await new GogQueuedDownloadService(api.Installer).DownloadAsync(Execution(settings,
            Plan(api, settings, "Game", "linux", "en", "one", "1.0", (entry, NativeArchiveInstaller))), "11",
            GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, outcome.State);
        settings = JsonSerializer.Deserialize<DownloadSettings>(JsonSerializer.Serialize(settings))!;
        var requests = api.RequestPaths.Count;
        var overview = await store.LoadOverviewAsync(settings);
        var receipt = Assert.Single(overview.Receipts);
        var source = await store.PrepareLocalInstallerAsync(settings, receipt, "Game", "1.0", default);
        var destination = root.GetPath("Library/Installed");
        await new LocalGameInstaller(root.GetPath("Library")).RunAsync(new(source.Source, LocalInstallPlatform.Linux,
            destination, LaunchCommandLineHelper.QuoteIfNeeded(destination), null), _ => { }, default);
        Assert.True(File.Exists(Path.Combine(destination, "play.sh")));
        var otherProvider = root.CreateFile("Spielearchiv/itch.io/Game/setup.sh", "other provider");
        var thirdProvider = root.CreateFile("Spielearchiv/Lokal/Game/setup.sh", "third provider");
        await using var q = new RemovalQueue(root.RootPath, settings);
        overview = await store.LoadOverviewAsync(settings);
        var index = new GogArchiveManifestStore.RemovalIndex(overview);
        var plan = index.Prepare(settings, "11", receipt.GenerationId, q.Manager.GetArchiveUse);
        Assert.Equal(Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock.None, plan.Block);
        Assert.Equal(Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock.None, await index.RemoveAsync(store, settings, plan, q.Manager, () => true));
        Assert.False(File.Exists(root.GetPath("Spielearchiv/GOG/Game/setup.sh")));
        Assert.True(File.Exists(Path.Combine(destination, "play.sh")));
        Assert.Equal(requests, api.RequestPaths.Count);
        Assert.Equal("other provider", File.ReadAllText(otherProvider));
        Assert.Equal("third provider", File.ReadAllText(thirdProvider));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ArchiveLocalInstallationRunsTheChosenNativeGenerationOffline(int schema)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string entry = "setup-old.sh";
        const string product = "11";
        api.AddProduct(product, "Game", [], api.Group("linux", "en", "one", "1.0", api.Part(entry, NativeArchiveInstaller)));
        root.CreateDirectory("archive/Game");
        var fixture = await Prepare(root, api, new GogArchiveAssignment(product, "Game", "Game"));
        var cache = new GogArchiveCheckStore(root.RootPath);
        var store = new GogArchiveManifestStore(checks: cache);
        var installerPath = root.GetPath("archive/Game/" + entry);
        if (schema == 4)
        {
            Serve(api, 1, entry, NativeArchiveInstaller);
            var service = new GogQueuedDownloadService(api.Installer);
            var outcome = await service.DownloadAsync(Execution(fixture.Settings,
                Plan(api, fixture.Settings, "Game", "linux", "en", "one", "1.0", (entry, NativeArchiveInstaller))), product,
                GogInstallPlatform.Linux, null, null, default);
            Assert.Equal(DownloadState.Completed, outcome.State);
            // The current publisher writes V5; explicitly seed the previous V4
            // schema to exercise the historical offline reader.
            var receipt = Assert.Single((await store.LoadOverviewAsync(fixture.Settings)).Receipts);
            var marker = root.GetPath("archive", receipt.Assignment.RelativePath, receipt.FileName);
            var legacy = JsonNode.Parse(File.ReadAllBytes(marker))!;
            legacy["schemaVersion"] = GogArchivePackageReceipt.CurrentSchema;
            File.WriteAllText(marker, legacy.ToJsonString());
        }
        else
        {
            root.CreateFile("archive/Game/" + entry, NativeArchiveInstaller);
            var saved = Saved(await Adopt(api, fixture));
            var path = root.GetPath("archive", "Game", saved.FileName);
            var json = JsonNode.Parse(File.ReadAllBytes(path))!;
            json["schemaVersion"] = GogArchivePackageReceipt.CurrentSchema;
            json["files"]![0]!["fileIdentity"]!["mode"] = null;
            File.WriteAllText(path, json.ToJsonString());
        }

        var receipts = await store.LoadOverviewAsync(fixture.Settings);
        var selected = Assert.Single(receipts.Receipts);
        Assert.Equal(GogArchivePackageReceipt.CurrentSchema, selected.SchemaVersion);
        var newer = root.CreateFile("archive/Game/setup-new.sh", "#!/bin/sh\nexit 71\n");
        api.AddProduct(product, "Game", [], api.Group("linux", "en", "one", "2.0", api.Part("setup-new.sh", "#!/bin/sh\nexit 71\n")));
        var current = await store.LoadAsync(fixture.Settings);
        Assert.Equal("2.0", Saved(await Adopt(api, fixture with { Snapshot = current })).VersionLabel);
        var content = await store.CheckGenerationIntegrityAsync(fixture.Settings, selected, null, default);
        Assert.Equal(GogArchiveIntegrityFinding.Match, Assert.Single(content.Files).Finding);
        await cache.RecordContentAsync(GogArchiveTarget.Capture(fixture.Settings), content.CheckBinding!, content.Observations);
        var requestCount = api.RequestPaths.Count;
        var mode = File.GetUnixFileMode(installerPath);
        var originalIdentity = LinuxFileSystemHelper.ReadEntryIdentity(installerPath);
        var destination = root.GetPath("library/Games/Old version");
        var engine = new LocalGameInstaller(root.GetPath("library"));
        using var opens = new GogArchiveManifestTests.OpenMonitor([installerPath, newer]);

        var source = await store.PrepareLocalInstallerAsync(fixture.Settings, selected, "Game", "1.0", default);
        Assert.True(source.ContentConfirmed);
        Assert.Equal("1.0", source.Version);
        var preparedReads = opens.CountOpens();
        Assert.InRange(preparedReads[installerPath], 1, 3);
        Assert.Equal(0, preparedReads[newer]);
        await engine.RunAsync(new(source.Source, LocalInstallPlatform.Linux, destination,
            LaunchCommandLineHelper.QuoteIfNeeded(destination), null), _ => { }, default);
        var launchedReads = opens.CountOpens();
        Assert.Equal(1, launchedReads[installerPath]);
        Assert.Equal(0, launchedReads[newer]);
        Assert.Equal("play.sh", Assert.Single(LocalGameInstaller.FindLaunchTargets(destination, LocalInstallPlatform.Linux, default)).Path);
        Assert.Equal(mode, File.GetUnixFileMode(installerPath));
        Assert.Equal(originalIdentity, LinuxFileSystemHelper.ReadEntryIdentity(installerPath));
        Assert.Equal(requestCount, api.RequestPaths.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchiveLocalInstallationUsesDocumentedWindowsDlcAndItsBinFilesInPlace(bool checkedContent)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        var executable = LocalGameInstallerTests.MakePe(root, "archive/Game/Versions/Old/dlc.exe");
        var header = File.ReadAllBytes(executable);
        header[68] = 0x4c;
        header[69] = 0x01;
        File.WriteAllBytes(executable, header);
        var bin1 = root.CreateFile("archive/Game/Versions/Old/dlc-1.bin", "first");
        var bin2 = root.CreateFile("archive/Game/Versions/Old/dlc-2.bin", "second");
        api.AddProduct("11", "Game", ["12"]);
        api.AddProduct("12", "Add-on", [], api.Group("windows", "de", "one", "1.0",
            api.Part("dlc.exe", Encoding.ASCII.GetString(header)), api.Part("dlc-1.bin", "first"), api.Part("dlc-2.bin", "second")));
        var fixture = await Prepare(root, api, new("11", "Game", "Game"),
            new GogArchiveAssignment("12", "Add-on", "Game", "11", InstallerSets: [new("Game/Versions/Old", "dlc.exe")]));
        var receipt = Saved(await Adopt(api, fixture));
        var count = api.RequestPaths.Count;
        var cache = new GogArchiveCheckStore(root.RootPath);
        var store = new GogArchiveManifestStore(checks: cache);
        if (checkedContent)
        {
            var report = await store.CheckGenerationIntegrityAsync(fixture.Settings, receipt, null, default);
            await cache.RecordContentAsync(GogArchiveTarget.Capture(fixture.Settings), report.CheckBinding!, report.Observations);
        }
        var library = root.CreateDirectory("library");
        var destination = root.CreateDirectory("library/Games/Game");
        var prefix = root.CreateDirectory("library/Prefixes/Game");
        var wine = root.CreateFile("runner/wine", """
            #!/bin/sh
            set -eu
            test "$1" = "$PWD/dlc.exe"
            test "$(cat ./dlc-1.bin)" = first
            test "$(cat ./dlc-2.bin)" = second
            printf installed > "$WINEPREFIX/addon.ok"
            """);
        File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var runner = new LocalInstallRunner("Test Wine", WinePrefixRuntime.Wine, wine);
        var engine = new LocalGameInstaller(library);
        var mapping = engine.PreviewWindowsTarget(runner, prefix, destination, null);
        Assert.Equal(@"R:\Game", mapping);
        using var opens = new GogArchiveManifestTests.OpenMonitor([executable, bin1, bin2]);
        var chosen = await store.PrepareLocalInstallerAsync(fixture.Settings, receipt, "Add-on", "1.0", default);
        Assert.Equal("11", chosen.BaseProductId);
        Assert.Equal(executable, chosen.Source.Path);
        Assert.Equal(checkedContent, chosen.ContentConfirmed);
        var reads = opens.CountOpens();
        Assert.InRange(reads[executable], 1, 2);
        Assert.Equal(0, reads[bin1]);
        Assert.Equal(0, reads[bin2]);
        Assert.True(MainWindowViewModel.IsArchiveInstallMatch(new MediaItem
        {
            CustomFields = new() { [CustomFieldKeyHelper.LocalArchiveProduct] = "gog:11" }
        }, "11"));
        Assert.False(MainWindowViewModel.IsArchiveInstallMatch(new MediaItem { Title = "Game" }, "11"));

        var request = new LocalInstallRequest(chosen.Source, LocalInstallPlatform.Windows, destination, "", null,
            runner, prefix, mapping, AdditionalSoftware: true);
        await engine.RunAsync(request, _ => { }, default);
        Assert.Equal("installed", File.ReadAllText(Path.Combine(prefix, "addon.ok")));
        var executionReads = opens.CountOpens();
        var hashReads = checkedContent ? 0 : 1;
        Assert.Equal(hashReads, executionReads[executable]);
        Assert.Equal(1 + hashReads, executionReads[bin1]);
        Assert.Equal(1 + hashReads, executionReads[bin2]);
        Assert.Equal(count, api.RequestPaths.Count);
        File.Delete(bin2);
        await Assert.ThrowsAsync<IOException>(() => engine.RunAsync(request, _ => { }, default));
    }

    [Fact]
    public async Task ArchiveLocalInstallationGuardsTheSourceUntilCancellationAndRejectsLateChanges()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string script = "#!/bin/sh\nprintf 'started\\n'\nsleep 30\n";
        var entry = root.CreateFile("archive/Game/setup.sh", script);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", script)));
        var fixture = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var receipt = Saved(await Adopt(api, fixture));
        var selected = await fixture.Store.PrepareLocalInstallerAsync(fixture.Settings, receipt, "Game", "1", default);
        var target = root.GetPath("library/Games/Game");
        var engine = new LocalGameInstaller(root.GetPath("library"));
        var request = new LocalInstallRequest(selected.Source, LocalInstallPlatform.Linux, target, "", null);
        await Assert.ThrowsAsync<IOException>(() => engine.RunAsync(request with
        {
            Destination = root.GetPath("archive/Game/new")
        }, _ => { }, default));
        Assert.False(Directory.Exists(root.GetPath("archive/Game/new")));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = engine.RunAsync(request, line => { if (line == "started") started.TrySetResult(); }, stop.Token);
        await started.Task.WaitAsync(stop.Token);
        var leasePath = root.GetPath("archive", GogArchiveManifest.LeaseName);
        using var writer = File.OpenRead(leasePath);
        Assert.False(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(writer));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        using (var after = File.OpenRead(leasePath))
            Assert.True(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(after));
        Assert.True(File.Exists(entry));

        File.AppendAllText(entry, "\n# external change");
        var later = root.GetPath("library/Games/Later");
        await Assert.ThrowsAsync<IOException>(() => engine.RunAsync(request with { Destination = later }, _ => { }, default));
        Assert.False(Directory.Exists(later));
    }

    [Fact]
    public async Task ArchiveLocalInstallationBlocksMatchingDamageAndIgnoresUnrelatedArchiveProducts()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var selectedPath = root.CreateFile("archive/Game/setup.sh", NativeArchiveInstaller);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", NativeArchiveInstaller)));
        var fixture = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var receipt = Saved(await Adopt(api, fixture));
        var manifest = (await fixture.Store.LoadAsync(fixture.Settings)).Document!;
        var unrelated = Enumerable.Range(10000, 861).Select(id =>
        {
            root.CreateDirectory("archive/Other " + id);
            return new GogArchiveAssignment(id.ToString(), "Other " + id, "Other " + id);
        }).ToArray();
        var unrelatedFile = root.CreateFile("archive/Other 10860/setup.sh", NativeArchiveInstaller);
        File.WriteAllText(root.GetPath("archive", GogArchiveManifest.FileName),
            JsonSerializer.Serialize(manifest with { Assignments = [.. manifest.Assignments, .. unrelated] },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var cache = new GogArchiveCheckStore(root.RootPath);
        var store = new GogArchiveManifestStore(checks: cache);
        var count = api.RequestPaths.Count;
        using var untouched = new GogArchiveManifestTests.OpenMonitor([unrelatedFile, root.GetPath("archive/Other 10860")]);
        var selected = await store.PrepareLocalInstallerAsync(fixture.Settings, receipt, "Game", "1", default);
        Assert.False(selected.ContentConfirmed);
        Assert.False(untouched.HasActivity());
        Assert.Equal(count, api.RequestPaths.Count);

        var report = await store.CheckGenerationIntegrityAsync(fixture.Settings, receipt, null, default);
        var content = Assert.Single(report.Observations);
        await cache.RecordContentAsync(GogArchiveTarget.Capture(fixture.Settings), report.CheckBinding!,
            [content with { Parts = [content.Parts[0] with { Finding = GogArchiveIntegrityFinding.Damaged }] }]);
        using var opens = new GogArchiveManifestTests.OpenMonitor([selectedPath]);
        await Assert.ThrowsAsync<IOException>(() => store.PrepareLocalInstallerAsync(fixture.Settings, receipt, "Game", "1", default));
        Assert.False(opens.HasActivity());
    }
}
