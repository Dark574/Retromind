using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveLocalCheckTests
{
    [Theory]
    [InlineData("setup_known_game_1.2_(1234).exe", null)]
    [InlineData("setup_known_game_1.2_(1234).exe", "setup_known_game_1.2_(1234)-1.bin")]
    [InlineData("gog_known_game.sh", null)]
    public async Task LibraryCheckUsesIgnoredImportSetsAndRestoresThemOnTheNextCheck(string installer, string? part)
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        api.AddProduct("11", "Known Game", []);
        var names = part == null ? new[] { installer } : [installer, part];
        var files = names.Select(name => root.CreateFile("archive/Unsorted/" + name, "installer data")).ToArray();
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var local = Assert.Single(preview.Rows).Installer!;
        Assert.Equal(names, local.Files);
        var ignored = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, preview.Manifest,
            [local.Reference], remove: false, preview, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, ignored.Status);
        Assert.Equal(names, Assert.Single(ignored.Snapshot!.IgnoredImports).Files);

        var extra = root.CreateFile("archive/Unsorted/setup_other.exe", "new installer");
        var service = new LibraryHealthService(root.RootPath, root.GetPath("Library"));
        using var monitor = new GogArchiveManifestTests.OpenMonitor(files);
        var mixed = await service.ScanAsync([], downloadSettings: setup.Settings);
        Assert.Equal(GogArchiveLocalStatus.Complete, mixed.Archive!.Status);
        Assert.Equal(new[]
        {
            (GogArchiveLocalFindingKind.InstallerCandidate, "Unsorted/setup_other.exe"),
            (GogArchiveLocalFindingKind.UnassignedDirectory, "Unsorted")
        }, mixed.Archive.Findings.Select(finding => (finding.Kind, finding.Path)));
        Assert.Equal(2, mixed.Issues.Count);

        File.Delete(extra);
        var fullyIgnored = await service.ScanAsync([], downloadSettings: setup.Settings);
        Assert.Equal(GogArchiveLocalStatus.Complete, fullyIgnored.Archive!.Status);
        Assert.Empty(fullyIgnored.Archive.Findings);
        Assert.Empty(fullyIgnored.Issues);

        var restored = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, ignored.Snapshot,
            [local.Reference], remove: true, preview: null, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        var next = await service.ScanAsync([], downloadSettings: setup.Settings);
        var restoredSet = Assert.Single(next.Archive!.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate);
        Assert.Equal("Unsorted/" + installer, restoredSet.Path);
        Assert.Equal(names.Select(name => "Unsorted/" + name), restoredSet.Installer!.Parts);
        Assert.Contains(next.Archive.Findings, finding =>
            finding is { Kind: GogArchiveLocalFindingKind.UnassignedDirectory, Path: "Unsorted" });
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task ConfirmedBindingTakesPrecedenceOverAnOlderIgnoreForTheWholeSet()
    {
        using var root = new TemporaryDirectory();
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var primary = root.CreateFile("archive/Box/setup.exe", "installer");
        root.CreateFile("archive/Box/setup-1.bin", "data");
        var snapshot = await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings),
            new("11", "Game", "Box", InstallerSets: [new("Box", "setup.exe")]));
        RestoreOldIgnores(snapshot, new("Box", ["setup.exe", "setup-1.bin"]));

        var check = store.CheckLocalInventory(settings, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, check.Status);
        var set = Assert.Single(check.Findings);
        Assert.Equal(GogArchiveLocalFindingKind.InstallerCandidate, set.Kind);
        Assert.Equal("Box/setup.exe", set.Path);
        Assert.Equal("11", set.Assignment?.ProductId);
        Assert.Equal(new[] { "Box/setup.exe", "Box/setup-1.bin" }, set.Installer!.Parts);

        File.Delete(primary);
        Assert.Contains(store.CheckLocalInventory(settings, default).Findings, finding =>
            finding is { Kind: GogArchiveLocalFindingKind.MissingInstaller, Path: "Box/setup.exe" });
    }

    [Fact]
    public async Task PackageReceiptTakesPrecedenceOverAnOlderIgnoreForTheWholeSet()
    {
        using var root = new TemporaryDirectory();
        using var api = GogArchiveAdoptionTests.SingleProduct("original");
        var recorded = root.CreateFile("archive/Box/setup.sh", "original");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api, setup));
        Assert.Equal("setup.sh", Assert.Single(receipt.Files).RelativePath);
        var extra = root.CreateFile("archive/Box/setup-1.bin", "unrecorded part");
        RestoreOldIgnores(await setup.Store.LoadAsync(setup.Settings), new("Box", ["setup.sh", "setup-1.bin"]));
        File.WriteAllText(recorded, "modified");

        using var monitor = new GogArchiveManifestTests.OpenMonitor([recorded, extra]);
        var check = setup.Store.CheckLocalInventory(setup.Settings, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, check.Status);
        Assert.Equal(new[]
        {
            (GogArchiveLocalFindingKind.ChangedInstaller, "Box/setup.sh"),
            (GogArchiveLocalFindingKind.InstallerCandidate, "Box/setup-1.bin")
        }, check.Findings.Select(finding => (finding.Kind, finding.Path)));
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task LibraryCheckFindsFileChangesAndCandidatesWithoutOpeningInstallersOrChangingArchive()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        var store = new GogArchiveManifestStore();
        root.CreateDirectory("Offline", "Box");
        root.CreateDirectory("Offline", "Removed game");
        var snapshot = await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Base", "Box"));
        snapshot = await GogArchiveManifestTests.Save(store, settings, snapshot, new("22", "DLC", "Box", "11"));
        snapshot = await GogArchiveManifestTests.Save(store, settings, snapshot, new("33", "Removed game", "Removed game"));

        var declared = root.CreateFile("Offline/Legacy/setup_unverified.sh", "unverified");
        var reference = new GogArchiveLocalInstallerSet(new("Legacy", "setup_unverified.sh"), ["setup_unverified.sh"],
            LinuxFileSystemHelper.ReadEntryIdentity(declared)!.Value);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await store.AddImportAssignmentsAsync(settings, snapshot,
            [new(new("44", "Legacy", "Legacy"), LinuxFileSystemHelper.ReadEntryIdentity(Path.GetDirectoryName(declared)!), reference)],
            () => true, default)).Status);

        const string data = "local sample bytes";
        var parts = new[] { "setup.exe", "setup-1.bin", "setup-2.bin", "setup-3.bin", "setup-4.bin" };
        var checksum = new GogDownloadChecksum(data.Length, Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(data))));
        var package = new GogInstallerPackage("11", GogInstallPlatform.Windows, "Base", "1",
            parts.Select(name => new GogInstallerDownloadFile("", name, data.Length) { Checksum = checksum }).ToArray())
            { Language = "en", GroupId = "windows" };
        var staged = parts.Select(name => root.CreateFile("staging/" + name, data)).ToArray();
        var target = await store.ResolveDestinationAsync(settings, GogArchiveVolume.Validate(settings), new("11", "Base", null), null, default);
        var published = await store.PublishDownloadAsync(target, package, new(root.GetPath("staging"), staged[0], staged), null, null, default);
        var generation = Path.GetRelativePath(root.GetPath("Offline"), published);
        Directory.Delete(root.GetPath("Offline", "Removed game"));
        File.Delete(declared);
        File.Delete(Path.Combine(published, "setup-1.bin"));
        var replaced = Path.Combine(published, "setup-2.bin");
        var previousTime = File.GetLastWriteTimeUtc(replaced);
        File.Move(replaced, root.GetPath("old-inode"));
        File.WriteAllText(replaced, data);
        File.SetLastWriteTimeUtc(replaced, previousTime);
        var renamed = Path.Combine(published, "renamed.bin");
        File.Move(Path.Combine(published, "setup-3.bin"), renamed);
        var touched = Path.Combine(published, "setup-4.bin");
        File.SetLastWriteTimeUtc(touched, File.GetLastWriteTimeUtc(touched).AddDays(-1));
        var added = root.CreateFile("Offline/Box/setup_new.exe", "new candidate");
        var unassigned = root.CreateFile("Offline/Originally named/Edition/setup_other.sh", "another candidate");
        var notes = root.CreateFile("Offline/Box/personal.txt", "keep");
        var mod = root.CreateFile("Offline/Box/my-addon.mod", "keep mod");
        var incoming = root.CreateFile($"Offline/Box/Versions/.incoming-{Guid.NewGuid():N}/setup.exe", "staging");
        var archiveBefore = ArchiveSnapshot(root.GetPath("Offline"));
        var service = new LibraryHealthService(root.RootPath, root.GetPath("Library"));

        LibraryHealthReport report;
        using (var monitor = new GogArchiveManifestTests.OpenMonitor(
            [Path.Combine(published, "setup.exe"), replaced, renamed, touched, added, unassigned, notes, mod, incoming]))
        {
            report = await service.ScanAsync([], downloadSettings: settings);
            Assert.False(monitor.HasActivity());
        }

        Assert.Equal(0, report.ItemCount);
        var check = Assert.IsType<GogArchiveLocalCheck>(report.Archive);
        Assert.Same(check, service.LastArchiveCheck);
        Assert.Equal(GogArchiveLocalStatus.Complete, check.Status);
        Assert.Equal(4, check.ProductCount);
        Assert.Equal(check.Findings.Count, report.Issues.Count);
        Assert.All(report.Issues, issue => Assert.Equal(LibraryHealthIssueKind.GogArchive, issue.Kind));
        Assert.Contains(check.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.MissingDirectory &&
            finding.Path == "Removed game" && finding.Assignment?.ProductId == "33");
        Assert.Equal(new[] { "Legacy/setup_unverified.sh", generation + "/setup-1.bin", generation + "/setup-3.bin" }.Order(),
            check.Findings.Where(finding => finding.Kind == GogArchiveLocalFindingKind.MissingInstaller).Select(finding => finding.Path).Order());
        Assert.Equal(new[] { generation + "/setup-2.bin", generation + "/setup-4.bin" },
            check.Findings.Where(finding => finding.Kind == GogArchiveLocalFindingKind.ChangedInstaller).Select(finding => finding.Path));
        Assert.Contains(check.Findings, finding => finding is { Kind: GogArchiveLocalFindingKind.InstallerCandidate, NeedsAssignment: false } &&
            finding.Path == "Box/setup_new.exe");
        Assert.Contains(check.Findings, finding => finding is { Kind: GogArchiveLocalFindingKind.InstallerCandidate, NeedsAssignment: true } &&
            finding.Path == "Originally named/Edition/setup_other.sh");
        Assert.Contains(check.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.UnassignedDirectory &&
            finding.Path == "Originally named/Edition");
        Assert.Contains(check.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate &&
            finding.Path == generation + "/renamed.bin");
        Assert.DoesNotContain(check.Findings, finding => finding.Path == generation + "/setup.exe" ||
            finding.Path.Contains(".incoming-", StringComparison.Ordinal) || finding.Path.EndsWith(".mod") || finding.Path.EndsWith(".txt"));

        using var provider = GogArchiveAdoptionTests.SingleProduct(data);
        using var archiveView = new GogArchiveInventoryViewModel(provider.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => throw new InvalidOperationException("The check must not request adoption."));
        archiveView.SetLocalArchiveCheck(check, show: true);
        await archiveView.LoadAssignments.ExecuteAsync(null);
        Assert.True(archiveView.HasLocalArchiveCheck);
        Assert.True(archiveView.ShowLocalArchive);
        Assert.True(archiveView.CanReviewUnassignedArchive);
        archiveView.SelectedArchiveRow = Assert.Single(archiveView.ArchiveRows, row => row.Product.Id == "11");
        archiveView.SelectedProductFinding = Assert.Single(archiveView.SelectedLocalFindings, row => row.Path == generation + "/setup-2.bin");
        Assert.True(archiveView.SelectedCanInvestigate);
        Assert.DoesNotContain(archiveView.SelectedLocalFindings, row => row.Path == "Box/setup_new.exe");
        Assert.Contains(archiveView.UnassignedArchiveFindings, row => row.Path == "Box/setup_new.exe");
        Assert.Contains(archiveView.UnassignedArchiveFindings, row => row.Path == "Originally named/Edition/setup_other.sh");
        archiveView.OpenLocalImport.Execute(null);
        Assert.Equal(2, archiveView.SelectedArchiveTab);
        Assert.Empty(provider.RequestPaths);
        Assert.Equal(archiveBefore, ArchiveSnapshot(root.GetPath("Offline")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrDifferentArchiveIsNeverDisplayedAsAnEmptyCompletedCheck(bool replacement)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        Directory.Move(root.GetPath("Offline"), root.GetPath("Detached"));
        if (replacement)
            root.CreateFile("Offline/Unrelated/setup.sh", "different archive");
        var service = new LibraryHealthService(root.RootPath, root.GetPath("Library"));
        var report = await service.ScanAsync([], downloadSettings: settings);
        Assert.NotNull(report.Archive);
        Assert.Equal(GogArchiveLocalStatus.Unavailable, report.Archive.Status);
        Assert.Equal(replacement ? GogArchiveManifestStatus.VolumeDifferent : GogArchiveManifestStatus.VolumeMissing, report.Archive.ManifestStatus);
        Assert.Empty(report.Archive.Findings);
        Assert.False(File.Exists(root.GetPath("Offline", GogArchiveVolume.MarkerName)));
        using var model = new LibraryHealthViewModel(service, [], () => settings);
        await model.LoadAsync();
        Assert.True(model.HasArchiveStatus);
        Assert.False(model.ShowEmptyResult);
    }

    [Fact]
    public async Task PrivateMount_LocalCheckReportsMissingMediumDespiteAnArchiveDirectoryOnTheFallbackMount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;

        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var backing = root.CreateDirectory("backing");
        root.CreateFile("backing/Offline/Game/setup.sh", "installer");
        var portal = root.CreateDirectory("portal");
        var fallback = root.CreateFile("portal/Offline/Fallback/setup.sh", "fallback");
        var service = new LibraryHealthService(root.RootPath, root.GetPath("Library"));
        DownloadSettings settings;
        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, portal);
        try
        {
            settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "portal/Offline" });
            var mounted = await service.ScanAsync([], downloadSettings: settings);
            Assert.Equal(GogArchiveLocalStatus.Complete, mounted.Archive!.Status);
            Assert.Contains(mounted.Archive.Findings, finding => finding.Path == "Game/setup.sh");
        }
        finally { GogArchiveManifestTests.MountCommand("umount", portal); }

        using var monitor = new GogArchiveManifestTests.OpenMonitor([fallback]);
        var missing = await service.ScanAsync([], downloadSettings: settings);
        Assert.Equal(GogArchiveLocalStatus.Unavailable, missing.Archive!.Status);
        Assert.Equal(GogArchiveManifestStatus.VolumeMissing, missing.Archive.ManifestStatus);
        Assert.Empty(missing.Issues);
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task InProgressPublicationAndUnsafeCandidatesAreNeverReportedAsACompleteCheck()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        root.CreateDirectory("Offline", "Game");
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        var store = new GogArchiveManifestStore();
        var snapshot = await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Game", "Game"));
        RestoreOldIgnores(snapshot, new("Game", ["setup.sh"]));
        var candidate = root.CreateFile("setup.sh", "outside");
        File.CreateSymbolicLink(root.GetPath("Offline", "Game", "setup.sh"), candidate);

        using (var exclusive = File.Open(root.GetPath("Offline", GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.True(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(exclusive));
            var busy = store.CheckLocalInventory(settings, default);
            Assert.Equal(GogArchiveLocalStatus.Busy, busy.Status);
            Assert.Empty(busy.Findings);
        }

        using var monitor = new GogArchiveManifestTests.OpenMonitor([candidate]);
        var partial = store.CheckLocalInventory(settings, default);
        Assert.Equal(GogArchiveLocalStatus.Partial, partial.Status);
        Assert.Contains(partial.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.Unreadable && finding.Path == "Game/setup.sh");
        Assert.False(monitor.HasActivity());
        Assert.Throws<OperationCanceledException>(() => store.CheckLocalInventory(settings, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task UnconfirmedSelectionDoesNotScanOrEnableArchiveFindings()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var candidate = root.CreateFile("Offline/Unassigned/setup.sh", "unconfirmed");
        using var monitor = new GogArchiveManifestTests.OpenMonitor([candidate]);
        var result = await new LibraryHealthService(root.RootPath, root.GetPath("Library"))
            .ScanAsync([], downloadSettings: new DownloadSettings { GogArchiveDirectory = "Offline" });
        Assert.Null(result.Archive);
        Assert.Empty(result.Issues);
        Assert.False(monitor.HasActivity());
        Assert.False(File.Exists(root.GetPath("Offline", GogArchiveManifest.LeaseName)));
    }

    private static string[] ArchiveSnapshot(string path) => Directory.GetFiles(path, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(path, file) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))))
        .Order(StringComparer.Ordinal).ToArray();

    internal static void RestoreOldIgnores(GogArchiveManifestSnapshot snapshot, GogArchiveIgnoredImport entry)
    {
        var document = snapshot.Document! with { IgnoredImports = [entry] };
        File.WriteAllText(Path.Combine(snapshot.Root!, GogArchiveManifest.FileName), JsonSerializer.Serialize(document,
            new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }));
    }
}
