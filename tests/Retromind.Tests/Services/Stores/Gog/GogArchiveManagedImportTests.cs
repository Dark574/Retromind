using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveManagedImportTests
{
    private const string Folder = "Return to Castle Wolfenstein";
    private const string BaseId = "1598952307";
    private const string UnrelatedId = "1441704976";
    private const string Version = "5.44c+december_ee_updates";
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ManagedRealRtcwReceiptsDoNotAddAnotherImportRow(bool dlcs, bool historicalBindings)
    {
        using var root = new TemporaryDirectory();
        using var api = Catalog(dlcs);
        var (setup, packages) = await Prepare(root, api, dlcs, historicalBindings);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var requests = api.RequestPaths.Count;
        var reviewed = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: GogArchiveImportAction.Review);

        AssertOnlyBoundInstallers(preview, packages);
        AssertOnlyBoundInstallers(reviewed, packages);
        Assert.Equal(requests, api.RequestPaths.Count);
        Assert.Equal(0, reviewed.HttpResponses);
    }

    [Fact]
    public async Task AdditionalUnknownInstallerInTheParentRemainsVisible()
    {
        using var root = new TemporaryDirectory();
        using var api = Catalog(dlcs: true);
        var (setup, packages) = await Prepare(root, api, dlcs: true, historicalBindings: true);
        const string extra = "Uncatalogued.exe";
        root.CreateFile($"archive/{Folder}/{extra}", "unrelated installer");

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var open = Assert.Single(preview.Rows, row => row.Status != GogArchiveImportStatus.Confirmed);
        Assert.Equal(new(Folder, extra), open.Installer?.Reference);
        Assert.False(open.IsRegisteredInstaller);
        AssertOnlyBoundInstallers(preview with { Rows = preview.Rows.Where(row => row != open).ToArray() }, packages);
    }

    [Theory]
    [InlineData("missing-primary")]
    [InlineData("missing-part")]
    [InlineData("unreadable-part")]
    [InlineData("damaged-receipt")]
    [InlineData("conflicting-receipt")]
    public async Task IncompleteOrConflictingManagedReceiptsDoNotSuppressTheParentFinding(string problem)
    {
        using var root = new TemporaryDirectory();
        using var api = Catalog(dlcs: true);
        var (setup, packages) = await Prepare(root, api, dlcs: true, historicalBindings: true);
        var receipt = packages[0];
        var receiptPath = root.GetPath("archive", Folder, receipt.FileName);
        var part = root.GetPath("archive", receipt.SourceDirectory, receipt.Files[1].RelativePath);
        switch (problem)
        {
            case "missing-primary":
                File.Delete(root.GetPath("archive", receipt.SourceDirectory, receipt.Files[0].RelativePath));
                break;
            case "missing-part":
                File.Delete(part);
                break;
            case "unreadable-part":
                File.SetUnixFileMode(part, UnixFileMode.None);
                break;
            case "damaged-receipt":
                await File.WriteAllTextAsync(receiptPath, "{");
                break;
            case "conflicting-receipt":
                await File.WriteAllTextAsync(receiptPath, JsonSerializer.Serialize(receipt with
                {
                    Assignment = receipt.Assignment with { BaseProductId = UnrelatedId }
                }, ReceiptJson));
                break;
        }

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var open = Assert.Single(preview.Rows, row => row.Path == Folder && row.Installer == null &&
            row.Status != GogArchiveImportStatus.Confirmed);
        Assert.Contains(open.Products, product => product.Id == packages[1].Assignment.ProductId);
        if (problem == "damaged-receipt")
            Assert.Equal(GogArchiveReadStatus.Partial, preview.ReadStatus);
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.Equal(0, preview.Metrics.HashPasses);
    }

    [Fact]
    public async Task ReceiptsStillSupportRecoveryWhenTheManifestIsMissing()
    {
        using var root = new TemporaryDirectory();
        using var api = Catalog(dlcs: true);
        var (setup, _) = await Prepare(root, api, dlcs: true, historicalBindings: true);
        File.Delete(root.GetPath("archive", GogArchiveManifest.FileName));
        File.Delete(root.GetPath("archive", GogArchiveManifest.BackupName));

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Assert.Equal(GogArchiveManifestStatus.Missing, preview.Manifest.Status);
        Assert.False(preview.CanInitializeIgnoreManifest);
        Assert.Contains(preview.Rows, row => row.Path == Folder && row.Installer == null &&
            row.Products.Any(product => product.Id == BaseId));
        Assert.Equal(0, preview.Metrics.HashPasses);
    }

    [Fact]
    public async Task MetadataOnlyFolderAssignmentStillAppearsWithoutAnInstaller()
    {
        using var root = new TemporaryDirectory();
        using var api = Catalog(dlcs: false);
        const string metadataFolder = "Metadata only";
        root.CreateDirectory("archive", metadataFolder);
        root.CreateFile($"archive/{metadataFolder}/.retromind-gog-{BaseId}-windows-{new string('A', 64)}", "");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment(BaseId, "RealRTCW", metadataFolder));

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var row = Assert.Single(preview.Rows);
        Assert.Equal(GogArchiveImportStatus.Confirmed, row.Status);
        Assert.Equal(metadataFolder, row.Path);
        Assert.Null(row.Installer);
        Assert.Equal(GogArchiveImportHint.Marker, row.Hints);
    }

    [Fact]
    public async Task FolderWideAssignmentRetainsItsOwnConfirmedRowBesideTheBoundVersion()
    {
        using var root = new TemporaryDirectory();
        using var api = Catalog(dlcs: false, includeDirectoryCompetitor: false);
        var (setup, packages) = await Prepare(root, api, dlcs: false, historicalBindings: false, directoryWide: true);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var folder = Assert.Single(preview.Rows, row => row.Installer == null);
        Assert.Equal(GogArchiveImportStatus.Confirmed, folder.Status);
        Assert.Equal(Folder, folder.Path);
        Assert.Equal(BaseId, Assert.Single(folder.Products).Id);
        AssertOnlyBoundInstallers(preview with { Rows = preview.Rows.Where(row => row != folder).ToArray() }, packages);
    }

    private static void AssertOnlyBoundInstallers(GogArchiveImportPreview preview, GogArchivePackageReceipt[] packages)
    {
        Assert.Equal(GogArchiveReadStatus.Available, preview.ReadStatus);
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.Equal(0, preview.Metrics.HashPasses);
        Assert.All(preview.Rows, row => Assert.Equal(GogArchiveImportStatus.Confirmed, row.Status));
        Assert.Equal(packages.Length, preview.Rows.Count);
        foreach (var package in packages)
        {
            var row = Assert.Single(preview.Rows, row => row.Products.Single().Id == package.Assignment.ProductId);
            Assert.Equal(package.SourceDirectory, row.Installer?.Reference.Directory);
            Assert.Equal(package.Files.Select(part => part.RelativePath), row.Installer!.Files);
        }
    }

    private static Api Catalog(bool dlcs, bool includeDirectoryCompetitor = true)
    {
        var ownedDlcs = dlcs ? new[] { "1170735221", "1611847231" } : [];
        string[] owned = includeDirectoryCompetitor ? [BaseId, UnrelatedId, .. ownedDlcs] : [BaseId, .. ownedDlcs];
        var api = new Api(owned, owned);
        api.AddProduct(BaseId, "RealRTCW", ownedDlcs);
        if (includeDirectoryCompetitor)
            api.AddProduct(UnrelatedId, Folder, []);
        if (dlcs)
        {
            api.AddProduct(ownedDlcs[0], "RealRTCW - Cursed Sands", []);
            api.AddProduct(ownedDlcs[1], "RealRTCW - German Voice Pack", []);
        }
        return api;
    }

    private static async Task<(GogArchiveAdoptionTests.Context Setup, GogArchivePackageReceipt[] Packages)> Prepare(
        TemporaryDirectory root, Api api, bool dlcs, bool historicalBindings, bool directoryWide = false)
    {
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var snapshot = setup.Snapshot;
        var releases = new List<(string Id, string Title, string Stem, bool Multipart)>
        {
            (BaseId, "RealRTCW", "realrtcw", true)
        };
        if (dlcs)
        {
            releases.Add(("1170735221", "RealRTCW - Cursed Sands", "realrtcw_-_cursed_sands", true));
            releases.Add(("1611847231", "RealRTCW - German Voice Pack", "realrtcw_-_german_voice_pack", false));
        }
        var packages = new List<GogArchivePackageReceipt>();
        foreach (var (id, title, stem, multipart) in releases)
        {
            var fileStem = $"setup_{stem}_5.44cplusdecember_ee_updates_(64bit)_(95898)";
            var main = fileStem + ".exe";
            var files = new Dictionary<string, byte[]> { [main] = Encoding.UTF8.GetBytes(id + " installer") };
            if (multipart)
                files.Add(fileStem + "-1.bin", Encoding.UTF8.GetBytes(id + " data"));
            var variant = new GogArchiveVariant(GogInstallPlatform.Windows, "en", "group", Version, files.Select(file =>
                new GogArchiveFileMetadata(null, file.Key, file.Value.Length, Convert.ToHexString(MD5.HashData(file.Value)))).ToArray());
            var revision = GogArchivePackageReceipt.CurrentRevision(id, variant);
            var payload = new GogInstallerPayload(1, revision, files.Select(file =>
                new GogInstallerPayload.FileDigest(file.Key, file.Value.Length, Convert.ToHexString(SHA256.HashData(file.Value)))).ToArray());
            var source = $"{Folder}/Versions/{Version} ({id}-windows-{payload.Revision})";
            var current = new GogArchiveInstallerReference(source, main);
            var assignment = new GogArchiveAssignment(id, title, Folder, id == BaseId ? null : BaseId, [current], directoryWide);
            var historical = new GogArchiveInstallerReference(Folder, $"setup_{stem}_5.44c-1.5ee_(64bit)_(95148).exe");
            var recorded = historicalBindings ? assignment with { InstallerSets = [historical, current] } : assignment;
            var directoryPath = root.CreateDirectory("archive", source);
            foreach (var (file, bytes) in files)
                await File.WriteAllBytesAsync(Path.Combine(directoryPath, file), bytes);
            snapshot = await GogArchiveManifestTests.Save(setup.Store, setup.Settings, snapshot, assignment);
            var identity = StoreDirectoryDeletionHelper.CaptureDirectory(directoryPath);
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(directoryPath, identity.Entry);
            var receipt = GogArchivePackageReceipt.Create(snapshot.ArchiveId!, recorded, source,
                new(new(id, title, assignment.BaseProductId), variant, GogArchiveEvidence.Current, payload.Files.Select(file =>
                    new GogArchivePartResult(file.Name, GogArchivePartStatus.Verified, file.Sha256, directory.ObserveFile(file.Name))).ToArray()))
                with { SourceIdentity = identity.Entry, Origin = GogArchiveReceiptOrigin.Downloaded };
            if (historicalBindings)
                receipt = receipt with
                {
                    SchemaVersion = GogArchivePackageReceipt.PreviousSchema,
                    Files = [.. receipt.Files.Select(part => part with { FileIdentity = part.FileIdentity with { Mode = 0 } })],
                    PreparedPublications = [new(Guid.NewGuid(), GogOriginalCompletion.PreparedInstallation,
                        [new(Guid.NewGuid(), historical, null, multipart ? 2 : 1)], QueueCompleted: true, PreparedConsent: Guid.NewGuid())]
                };
            root.CreateFile($"archive/{Folder}/{receipt.FileName}", JsonSerializer.Serialize(receipt, ReceiptJson));
            packages.Add(receipt);
        }
        return (setup with { Snapshot = snapshot }, packages.ToArray());
    }
}
