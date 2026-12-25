using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.Services.Stores.Itch;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class MetadataProviderBackupTests
{
    private static MetadataBackupContent Content(DownloadSettings settings) => new("[]", JsonSerializer.Serialize(new AppSettings { Downloads = settings }));

    private static async Task<(LocalArchiveStore Store, LocalArchiveImportResult Added)> AddLocal(TemporaryDirectory root,
        string name = "Close Combat I", string path = "Spielearchiv/Lokal/Close Combat I/setup.run", LocalArchiveGameLink? link = null)
    {
        var store = new LocalArchiveStore(root.RootPath);
        await store.PrepareFolderAsync();
        var file = root.CreateFile(path, "#!/bin/sh\nexit 0\n");
        var preview = await store.InspectAsync(file);
        var added = await store.ImportAsync(new(preview, [], null, name, link == null ? LocalArchivePackageType.MainGame : LocalArchivePackageType.Patch,
            name, "1.2", "en", true, link, "Bonus zu Close Combat II"));
        return (store, added);
    }

    private static async Task<ItchArchiveStore.Published> Publish(TemporaryDirectory root, ItchArchiveStore store,
        DownloadSettings settings, ItchArchiveTarget target, long id, long number, string text) =>
        await ItchArchiveStoreTests.F26Publish(root, store, settings, ItchArchiveStoreTests.F26Plan(target, id, number), text);

    [Fact]
    public async Task F27_CompleteSharedZipHasIndependentSectionsAndNoCredentialsOrCleanupAuthority()
    {
        using var root = new TemporaryDirectory();
        var gog = GogArchiveBackupTests.MakeFixture(root);
        var (itch, selection, target) = ItchArchiveStoreTests.Configure(root, root.CreateDirectory("itch"));
        var settings = selection with { GogArchiveDirectory = gog.Settings.GogArchiveDirectory, GogArchiveIdentity = gog.Settings.GogArchiveIdentity };
        await Publish(root, itch, settings, target, 11, 1, "old");
        settings = itch.AllowFutureCleanup(settings);
        var plan = itch.AuthorizeSelectedCleanup(settings, "2", "linux", ItchArchiveStoreTests.F26Plan(target, 12, 2));
        await ItchArchiveStoreTests.F26Publish(root, itch, settings, plan, "new");
        Assert.NotNull(itch.Browse(settings).Cleanup);
        var (local, added) = await AddLocal(root);
        var service = new MetadataBackupService(root.RootPath);
        var json = JsonNode.Parse(Content(settings).SettingsJson)!.AsObject();
        json[nameof(AppSettings.ParentalLockPasswordEncrypted)] = "private-test-password";
        json[nameof(AppSettings.Scrapers)] = new JsonArray(new JsonObject { ["Id"] = "synthetic", ["EncryptedApiKey"] = "private-test-api-key" });
        var backup = await service.CreateBackupAsync(new("[]", json.ToJsonString()), MetadataBackupReason.Manual);
        Assert.True(backup.IsComplete);
        Assert.Equal(2, backup.ItchArchive.PackageReceipts);
        Assert.Equal(1, backup.LocalArchive.PackageReceipts);
        Assert.Equal(3, backup.Archive.PackageReceipts);
        using var zip = ZipFile.OpenRead(backup.FilePath);
        var entries = zip.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Contains(MetadataBackupService.ItchSectionName, entries);
        Assert.Contains(MetadataBackupService.LocalSectionName, entries);
        Assert.DoesNotContain(entries, path => path.EndsWith(".run") || path.EndsWith(".zip") || path.EndsWith(".bin"));
        var content = await service.ReadBackupAsync(backup.FilePath);
        Assert.DoesNotContain("private-test", content.SettingsJson);
        Assert.DoesNotContain(nameof(DownloadSettings.ItchCleanupApproval), content.SettingsJson);
        var snapshot = ItchArchiveStore.ValidateBackup(Read(zip, MetadataBackupService.ItchSectionName));
        Assert.Null(snapshot.Manifest.Cleanup);
        Assert.Equal(itch.Browse(settings).Packages, snapshot.Manifest.Packages);
        Assert.Equal(added.Package, Assert.Single(Assert.Single(LocalArchiveStore.ValidateBackup(Read(zip, MetadataBackupService.LocalSectionName)).Manifest.Products).Packages).Id);
        Assert.NotNull(itch.Browse(settings).Cleanup);
        Assert.NotNull(await local.BrowseAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F27_ItchMissingReceiptAndManifestRecoveryProtectsNewerAndModifiedMetadata(bool corrupt)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var first = await Publish(root, store, settings, target, 91, 5, "Dwarf Fortress A");
        var second = await Publish(root, store, settings, target, 80, 6, "Dwarf Fortress B");
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        File.Delete(Path.Combine(first.Directory.Path, "receipt.json"));
        var newer = await Publish(root, store, settings, target, 81, 7, "Dwarf Fortress C");
        var selected = store.ListProduct(settings, "2").Single(entry => entry.Receipt.Generation == second.Receipt.Generation);
        store.SetVersion(settings, selected, "custom newer label");
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.Equal(ProviderRestoreState.Recoverable, review.Review.Entries.Single(entry => entry.Id == first.Receipt.Generation).State);
        Assert.Equal(ProviderRestoreState.Protected, review.Review.Entries.Single(entry => entry.Id == second.Receipt.Generation).State);
        Assert.Equal(1, await service.RestoreProviderMetadataAsync(review, settings, true));
        Assert.Equal(3, store.Browse(settings).Packages.Length);
        Assert.Equal("custom newer label", store.Browse(settings).VersionOverrides![second.Receipt.Generation]);
        Assert.True(File.Exists(Path.Combine(first.Directory.Path, "receipt.json")));
        var manifest = root.GetPath("archive", ItchArchiveStore.ManifestName);
        if (corrupt) File.WriteAllText(manifest, "broken JSON"); else File.Delete(manifest);
        var protectedReview = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.False(protectedReview.Review.CanApply); // A later physical generation is unaccounted for.
        Assert.True(File.Exists(Path.Combine(newer.Directory.Path, Path.GetFileName(newer.Receipt.PackagePath))));
        var current = await service.GetBackupsAsync();
        Assert.Single(current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F27_ItchEmergencyReconstructsOnlyKnownPackagesAndNeverReplaysCleanup(bool corrupt)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var previous = await Publish(root, store, settings, target, 91, 5, "A");
        settings = store.AllowFutureCleanup(settings);
        var next = store.AuthorizeSelectedCleanup(settings, "2", "linux", ItchArchiveStoreTests.F26Plan(target, 80, 6));
        await ItchArchiveStoreTests.F26Publish(root, store, settings, next, "B");
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        var manifest = root.GetPath("archive", ItchArchiveStore.ManifestName);
        if (corrupt) File.WriteAllText(manifest, "broken"); else File.Delete(manifest);
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.True(review.Review.RebuildManifest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreProviderMetadataAsync(review, settings, true));
        settings = settings.ProtectItchPackages();
        Assert.Equal(2, await service.RestoreProviderMetadataAsync(review, settings, true));
        Assert.Null(store.Browse(settings).Cleanup);
        Assert.True(File.Exists(root.GetPath("archive", previous.Receipt.PackagePath)));
        Assert.Equal(2, store.Browse(settings).Packages.Length);
        if (corrupt) Assert.Single(Directory.GetFiles(root.GetPath("archive"), ".metadata-restore-quarantine-*"));
        var repeated = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.False(repeated.Review.CanApply);
    }

    [Fact]
    public async Task F27_ItchStalePreviewAndMissingPayloadAreSafe()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var previous = await Publish(root, store, settings, target, 10, 1, "old");
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        File.Delete(Path.Combine(previous.Directory.Path, "receipt.json"));
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.True(review.Review.CanApply);
        File.Delete(root.GetPath("archive", previous.Receipt.PackagePath));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreProviderMetadataAsync(review, settings, true));
        var missing = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.Equal(ProviderRestoreState.MissingFile, Assert.Single(missing.Review.Entries).State);
        Assert.False(File.Exists(Path.Combine(previous.Directory.Path, "receipt.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F27_LocalEmergencyPreservesMultipartAndGameLink(bool corrupt)
    {
        using var root = new TemporaryDirectory();
        var (store, main) = await AddLocal(root);
        var link = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Gog, Guid.NewGuid(), "1234", "Red Faction")!;
        var exe = LocalGameInstallerTests.MakePe(root, "Spielearchiv/Lokal/SpellForce/setup.exe");
        root.CreateFile("Spielearchiv/Lokal/SpellForce/setup-1.bin", "part one");
        root.CreateFile("Spielearchiv/Lokal/SpellForce/setup-2.bin", "part two");
        var picked = await store.InspectAsync(exe);
        var patch = await store.ImportAsync(new(picked, picked.Candidates.Select(candidate => candidate.File).ToArray(), null,
            "Alpine Faction", LocalArchivePackageType.Patch, "Patch", "1.2", "en", true, link, "Community patch"));
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(new()), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.LocalArchive.Status);
        var manifest = Path.Combine(store.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        if (corrupt) File.WriteAllText(manifest, "broken JSON"); else File.Delete(manifest);
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, new(), false));
        Assert.True(review.Review.RebuildManifest);
        Assert.Equal(2, await service.RestoreProviderMetadataAsync(review, new(), false));
        var restored = (await store.BrowseAsync())!;
        Assert.Contains(restored.Products, product => product.Id == main.Product);
        var package = restored.Products.Single(product => product.Id == patch.Product).Packages.Single();
        Assert.Equal(LocalArchivePackageType.Patch, package.Type);
        Assert.Equal(link, package.GameLink);
        Assert.Equal(new[] { "SpellForce/setup-1.bin", "SpellForce/setup-2.bin" }, package.Companions);
        Assert.Equal(4, restored.Files.Length);
        Assert.True(File.Exists(exe));
        var repeated = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, new(), false));
        Assert.False(repeated.Review.CanApply);
    }

    [Fact]
    public async Task F27_RotationPreservesLastCompleteBackupOfDisconnectedProvider()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        await Publish(root, store, settings, target, 1, 1, "A");
        var time = DateTimeOffset.UtcNow;
        var service = new MetadataBackupService(root.RootPath, () => time);
        var full = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.OnStartup);
        Directory.Move(root.GetPath("archive"), root.GetPath("offline"));
        for (var index = 0; index < 12; index++)
        {
            time = time.AddSeconds(1);
            var partial = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.OnStartup);
            Assert.False(partial.IsComplete);
            Assert.Equal(MetadataArchiveBackupStatus.VolumeMissing, partial.ItchArchive.Status);
        }
        Assert.True(File.Exists(full.FilePath));
        Assert.Equal(11, (await service.GetBackupsAsync()).Count);
        Directory.Move(root.GetPath("offline"), root.GetPath("archive"));
        time = time.AddSeconds(1);
        Assert.True((await service.CreateBackupAsync(Content(settings), MetadataBackupReason.OnStartup)).IsComplete);
        Assert.False(File.Exists(full.FilePath));
    }

    [Fact]
    public async Task F28F_InPlaceArchiveManifestLossCannotReplaceLastCompleteBackup()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var path = ItchArchiveStoreTests.CreateZip(root.CreateDirectory("archive/manual"), "installer", "game.zip");
        var plan = ItchArchiveStoreTests.ImportPlan(root, target, path);
        using var input = plan.LocalSource!.Open(root.RootPath);
        var published = await store.PublishAsync(ItchArchiveStoreTests.Order(plan), input,
            await input.HashAsync(null, null, default), settings, default);
        Assert.True(published.Receipt.InPlace);
        Assert.False(Directory.Exists(root.GetPath("archive/Games")));
        var time = DateTimeOffset.UtcNow;
        var service = new MetadataBackupService(root.RootPath, () => time);
        var full = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.OnStartup);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, full.ItchArchive.Status);
        File.Delete(root.GetPath("archive", ItchArchiveStore.ManifestName));
        for (var index = 0; index < 12; index++)
        {
            time = time.AddSeconds(1);
            var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.OnStartup);
            Assert.NotEqual(MetadataArchiveBackupStatus.Complete, backup.ItchArchive.Status);
            Assert.False(File.Exists(root.GetPath("archive", ItchArchiveStore.ManifestName)));
        }
        Assert.True(File.Exists(full.FilePath));
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(full.FilePath, settings, true));
        Assert.Equal(1, await service.RestoreProviderMetadataAsync(review, settings, true));
        Assert.Equal(published.Receipt, Assert.Single(store.List(settings)).Receipt);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task F28F_GogAndLocalManifestLossCannotReplaceLastCompleteBackup()
    {
        using var root = new TemporaryDirectory();
        var gog = GogArchiveBackupTests.MakeFixture(root);
        var (local, _) = await AddLocal(root);
        var time = DateTimeOffset.UtcNow;
        var service = new MetadataBackupService(root.RootPath, () => time);
        var full = await service.CreateBackupAsync(Content(gog.Settings), MetadataBackupReason.OnStartup);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, full.Archive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, full.LocalArchive.Status);
        var gogManifest = root.GetPath("archive", GogArchiveManifest.FileName);
        var localManifest = Path.Combine(local.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        File.Delete(gogManifest);
        File.Delete(localManifest);
        for (var index = 0; index < 12; index++)
        {
            time = time.AddSeconds(1);
            var backup = await service.CreateBackupAsync(Content(gog.Settings), MetadataBackupReason.OnStartup);
            Assert.NotEqual(MetadataArchiveBackupStatus.Complete, backup.Archive.Status);
            Assert.NotEqual(MetadataArchiveBackupStatus.Complete, backup.LocalArchive.Status);
            Assert.False(File.Exists(gogManifest));
            Assert.False(File.Exists(localManifest));
        }
        Assert.True(File.Exists(full.FilePath));
        var gogReview = Assert.IsType<PreparedArchiveRestore>(await service.PreviewArchiveRestoreAsync(full.FilePath, gog.Settings));
        var restored = await service.RestoreArchiveMetadataAsync(gogReview, gog.Settings,
            gogReview.Plan.Entries.Where(entry => entry.CanSelect).Select(entry => entry.Key).ToArray());
        Assert.Equal(GogArchiveRestoreStatus.Finished, restored.Status);
        Assert.True(File.Exists(gogManifest));
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(full.FilePath, gog.Settings, false));
        Assert.Equal(1, await service.RestoreProviderMetadataAsync(review, gog.Settings, false));
        Assert.True(File.Exists(localManifest));
    }

    [Theory]
    [InlineData("clear-after")]
    [InlineData("clear-before")]
    [InlineData("unchanged")]
    public async Task F28F_ExplicitlyClearedItchVersionIsVisibleToBackupReview(string scenario)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var zip = ItchArchiveStoreTests.CreateZip(root.CreateDirectory("archive/manual"), "installer", "game.zip");
        var plan = ItchArchiveStoreTests.ImportPlan(root, target, zip);
        plan = plan with { Archive = plan.Archive! with { ManualVersion = "1.3 Beta" } };
        using var input = plan.LocalSource!.Open(root.RootPath);
        var published = await store.PublishAsync(ItchArchiveStoreTests.Order(plan), input,
            await input.HashAsync(null, null, default), settings, default);
        if (scenario == "clear-before") store.SetVersion(settings, store.List(settings).Single(), null);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        if (scenario == "clear-after") store.SetVersion(settings, store.List(settings).Single(), null);
        if (scenario == "clear-before") store.SetVersion(settings, store.List(settings).Single(), "1.3 Beta");
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.Equal(scenario == "unchanged" ? ProviderRestoreState.Identical : ProviderRestoreState.Protected,
            review.Review.Entries.Single(entry => entry.Id == published.Receipt.Generation).State);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("unknown-version")]
    [InlineData("unexpected-path")]
    [InlineData("changed-hash")]
    [InlineData("unknown-provider-version")]
    [InlineData("unsafe-provider-path")]
    public async Task F27_ProviderZipRejectsUnexpectedOrDamagedMetadata(string mode)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        await Publish(root, store, settings, target, 1, 1, "A");
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        using (var zip = ZipFile.Open(backup.FilePath, ZipArchiveMode.Update))
        {
            if (mode == "duplicate") zip.CreateEntry(MetadataBackupService.ItchSectionName);
            else if (mode == "unexpected-path") zip.CreateEntry("itch-archive/../file");
            else if (mode == "changed-hash") Replace(zip, MetadataBackupService.ItchSectionName, "{}");
            else if (mode is "unknown-provider-version" or "unsafe-provider-path")
            {
                var section=JsonNode.Parse(Read(zip,MetadataBackupService.ItchSectionName))!.AsObject();
                if(mode=="unknown-provider-version")section["Version"]=999;
                else section["Manifest"]!["Packages"]![0]!["PackagePath"]="../foreign.zip";
                var payload=section.ToJsonString();Replace(zip,MetadataBackupService.ItchSectionName,payload);
                var outer=JsonNode.Parse(Read(zip,"backup-manifest.json"))!.AsObject();
                outer["itchSha256"]=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
                Replace(zip,"backup-manifest.json",outer.ToJsonString());
            }
            else
            {
                var manifest = JsonNode.Parse(Read(zip, "backup-manifest.json"))!.AsObject();
                manifest["formatVersion"] = 999;
                Replace(zip, "backup-manifest.json", manifest.ToJsonString());
            }
        }
        Assert.False(Assert.Single(await service.GetBackupsAsync()).IsValid);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ReadBackupAsync(backup.FilePath));
    }

    [Theory]
    [InlineData(true, "BeforeArchiveManifestPublish")]
    [InlineData(true, "AfterArchiveManifestPublish")]
    [InlineData(false, "BeforeArchiveManifestPublish")]
    [InlineData(false, "AfterArchiveManifestPublish")]
    public async Task F27_ActualProcessExitDuringProviderManifestRecovery(bool itch, string boundary)
    {
        using var root = new TemporaryDirectory();
        DownloadSettings settings;
        string manifest;
        if (itch)
        {
            var setup = ItchArchiveStoreTests.Configure(root);
            settings = setup.Settings;
            await Publish(root, setup.Store, settings, setup.Target, 1, 1, "A");
            manifest = root.GetPath("archive", ItchArchiveStore.ManifestName);
        }
        else
        {
            var (store, _) = await AddLocal(root);
            settings = new();
            manifest = Path.Combine(store.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        }
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        File.Delete(manifest);
        root.CreateFile("restore-settings.json", JsonSerializer.Serialize(settings));
        root.CreateFile("restore-zip.txt", backup.FilePath);
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(MetadataProviderBackupTests).Assembly.Location, "--provider-metadata-restore-probe", root.RootPath, itch ? "itch" : "local", boundary })
            start.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(start, TimeSpan.FromSeconds(30));
        Assert.True(code == 78, stdout + stderr);
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, itch));
        if (boundary == "BeforeArchiveManifestPublish")
        {
            Assert.False(File.Exists(manifest));
            Assert.True(review.Review.RebuildManifest);
            Assert.Equal(1, await service.RestoreProviderMetadataAsync(review, settings, itch));
        }
        else Assert.False(review.Review.CanApply);
        Assert.True(File.Exists(manifest));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(manifest)!, ".metadata-restore-*.tmp"));
        Assert.True((await service.GetBackupsAsync()).Single().IsValid);
    }

    internal static async Task<int> RunRestoreProbeAsync(string root, string provider, string boundary)
    {
        var settings = JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllText(Path.Combine(root, "restore-settings.json")))!;
        var backup = File.ReadAllText(Path.Combine(root, "restore-zip.txt"));
        var service = new MetadataBackupService(root, checkpoint: (stage, _) =>
        {
            if (stage.ToString() == boundary) Environment.Exit(78);
        });
        if (provider == "combined")
        {
            var areas = MetadataRestoreAreas.Itch | MetadataRestoreAreas.Local;
            var reviewAll = await service.PreviewRestoreAsync(backup, areas, settings);
            var transaction = new MetadataRestoreTransaction(root);
            var completed = MetadataRestoreAreas.None;
            await service.ApplyArchiveAreasAsync(reviewAll, settings, [], () => Task.CompletedTask, progress: area =>
            {
                completed |= area;
                transaction.RecordAreas(new(1, Path.GetFileName(backup), areas, completed));
                if (area == MetadataRestoreAreas.Itch) Environment.Exit(79);
            });
            return 2;
        }
        var itch = provider == "itch";
        var review = await service.PreviewProviderRestoreAsync(backup, settings, itch);
        await service.RestoreProviderMetadataAsync(review!, settings, itch);
        return 2;
    }

    [Fact]
    public async Task F27_ActualProcessExitBetweenProvidersLeavesReviewableIndependentCommits()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var published = await Publish(root, store, settings, target, 1, 1, "A");
        var (local, _) = await AddLocal(root);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        var receipt = Path.Combine(published.Directory.Path, "receipt.json");
        var manifest = Path.Combine(local.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        File.Delete(receipt); File.Delete(manifest);
        root.CreateFile("restore-settings.json", JsonSerializer.Serialize(settings));
        root.CreateFile("restore-zip.txt", backup.FilePath);
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(MetadataProviderBackupTests).Assembly.Location, "--provider-metadata-restore-probe", root.RootPath, "combined", "between" })
            start.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(start, TimeSpan.FromSeconds(30));
        Assert.True(code == 79, stdout + stderr);
        Assert.True(service.HasInterruptedRestore);
        Assert.True(File.Exists(receipt)); Assert.False(File.Exists(manifest));
        var review = await service.PreviewRestoreAsync(backup.FilePath, MetadataRestoreAreas.Itch | MetadataRestoreAreas.Local, settings);
        Assert.True(review.IsReady); Assert.False(review.Itch!.Review.CanApply); Assert.True(review.Local!.Review.CanApply);
        await service.ApplyArchiveAreasAsync(review, settings, [], () => Task.CompletedTask);
        new MetadataRestoreTransaction(root.RootPath).ClearAreas();
        Assert.False(service.HasInterruptedRestore); Assert.True(File.Exists(manifest)); Assert.Single(store.Browse(settings).Packages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F27_PrivateMount_ProviderRestoreRejectsForeignFileMount(bool itch)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        string path, manifest;
        DownloadSettings settings;
        if (itch)
        {
            var setup = ItchArchiveStoreTests.Configure(root);
            settings = setup.Settings;
            var receipt = await Publish(root, setup.Store, settings, setup.Target, 1, 1, "A");
            path = root.GetPath("archive", receipt.Receipt.PackagePath);
            manifest = root.GetPath("archive", ItchArchiveStore.ManifestName);
        }
        else
        {
            var (store, _) = await AddLocal(root);
            settings = new();
            path = Path.Combine(store.ArchiveFolder, "Close Combat I/setup.run");
            manifest = Path.Combine(store.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        }
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        var bytes = File.ReadAllBytes(path);
        File.Delete(manifest);
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, itch));
        Assert.True(review.Review.CanApply);
        var foreign = root.CreateFile("foreign", "synthetic foreign file");
        GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, path);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => service.RestoreProviderMetadataAsync(review, settings, itch));
            Assert.False(File.Exists(manifest));
            Assert.Equal("synthetic foreign file", File.ReadAllText(path));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", path); }
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task F27_ManualItchPackageRetainsOriginAndAssociationAfterRecovery()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var zip = ItchArchiveStoreTests.CreateZip(root.CreateDirectory("manual"), "Strike Alert synthetic", "Strike Alert.zip");
        var plan = ItchArchiveStoreTests.ImportPlan(root, target, zip);
        var job = ItchArchiveStoreTests.Order(plan) with { Platform = "windows" };
        using var input = plan.LocalSource!.Open(root.RootPath);
        var published = await store.PublishAsync(job, input, await input.HashAsync(null, null, default), settings, default);
        var entry = store.List(settings).Single();
        store.SetAssociation(settings, entry, new(2, 17, 90, ItchArchiveStoreTests.F26Plan(target, 90, 5).Archive!.Offer), confirmMerge: true);
        entry = store.List(settings).Single();
        store.SetVersion(settings, entry, "99.0");
        var backup = await new MetadataBackupService(root.RootPath).CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        var service = new MetadataBackupService(root.RootPath);
        File.Delete(root.GetPath("archive", ItchArchiveStore.ManifestName));
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.Equal(1, await service.RestoreProviderMetadataAsync(review, settings, true));
        var restored = store.ListProduct(settings, published.Receipt.ProductKey).Single();
        Assert.Equal(ItchArchiveOrigin.Manual, restored.Receipt.Origin);
        Assert.Equal("99.0", restored.ManualVersion);
        Assert.Equal(2, restored.Association.GameId);
        Assert.Equal(17, restored.Association.UploadId);
        Assert.Equal(published.Receipt, restored.Receipt);
    }

    [Theory]
    [InlineData("unconfigured")]
    [InlineData("empty")]
    [InlineData("missing-receipt")]
    [InlineData("damaged-manifest")]
    public async Task F27_CaptureDistinguishesUnconfiguredEmptyAndPartialProvider(string mode)
    {
        using var root = new TemporaryDirectory();
        var settings = new DownloadSettings();
        MetadataArchiveBackupStatus expected;
        if (mode == "unconfigured") expected = MetadataArchiveBackupStatus.NotConfigured;
        else
        {
            var setup = ItchArchiveStoreTests.Configure(root);
            settings = setup.Settings;
            if (mode == "empty") expected = MetadataArchiveBackupStatus.Complete;
            else
            {
                var published = await Publish(root, setup.Store, settings, setup.Target, 1, 1, "A");
                if (mode == "missing-receipt") { File.Delete(Path.Combine(published.Directory.Path, "receipt.json")); expected = MetadataArchiveBackupStatus.Partial; }
                else { File.WriteAllText(root.GetPath("archive", ItchArchiveStore.ManifestName), "damaged"); expected = MetadataArchiveBackupStatus.Failed; }
            }
        }
        var (_, _) = await AddLocal(root);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(expected, backup.ItchArchive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Complete,backup.LocalArchive.Status);
        Assert.True((await service.GetBackupsAsync()).Single().IsValid);
    }

    [Fact]
    public async Task F27_ActualPublishedV1BackupDoesNotOfferOrOverwriteCurrentArchives()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        await Publish(root, store, settings, target, 1, 1, "current");
        var (local, _) = await AddLocal(root);
        var service = new MetadataBackupService(root.RootPath);
        Directory.CreateDirectory(service.BackupDirectory);
        var path = Path.Combine(service.BackupDirectory, "RetromindMetadata-v1.zip");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "TestData", "MetadataBackup-0.2.5-alpha.zip"), path);
        var before = File.ReadAllBytes(path);
        var info = Assert.Single(await service.GetBackupsAsync());
        Assert.True(info.IsValid);
        Assert.Equal(MetadataArchiveBackupStatus.Legacy, info.ItchArchive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Legacy, info.LocalArchive.Status);
        var restored = await service.ReadBackupAsync(path);
        Assert.Contains("Legacy synthetic library", restored.LibraryJson);
        Assert.Null(await service.PreviewProviderRestoreAsync(path, settings, true));
        Assert.Null(await service.PreviewProviderRestoreAsync(path, settings, false));
        Assert.Single(store.Browse(settings).Packages);
        Assert.Single((await local.BrowseAsync())!.Products);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task F27_ConcurrentArchiveChangeDoesNotProduceACompleteMixedSnapshot()
    {
        using var root = new TemporaryDirectory();
        var gog = GogArchiveBackupTests.MakeFixture(root);
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root, root.CreateDirectory("itch"));
        settings = settings with { GogArchiveDirectory = gog.Settings.GogArchiveDirectory, GogArchiveIdentity = gog.Settings.GogArchiveIdentity };
        await Publish(root, store, settings, target, 1, 1, "A");
        await AddLocal(root);
        var changed = false;
        var source = new Retromind.Services.Stores.Gog.GogArchiveManifestStore((boundary, _) =>
        {
            if (changed || boundary != Retromind.Services.Stores.Gog.GogArchiveManifestCheckpoint.BackupCaptured) return;
            changed = true;
            store.SetVersion(settings, store.List(settings).Single(), "changed concurrently");
        });
        var service = new MetadataBackupService(root.RootPath, archiveStore: source);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.True(changed);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Archive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Partial, backup.ItchArchive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.LocalArchive.Status);
        Assert.False(backup.IsComplete);
    }

    [Fact]
    public async Task F27_LocalSelectivelyRecreatesMissingRegistrationWithoutOverwritingNewerPackage()
    {
        using var root = new TemporaryDirectory();
        var (store, original) = await AddLocal(root);
        var catalog = (await store.CatalogAsync())!;
        var group = catalog.Index.Products[original.Product];
        var installer = Assert.Single(group.Packages);
        var link = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, "existing-library-game")!;
        var edit = new LocalArchivePackageEdit(new(catalog.Manifest.Archive, group.Id, installer.Id), group,
            installer, group.Id, group.Title, installer.Name, installer.Type, installer.Version, installer.Language)
        {
            GameLink = link,
            MainChoice = new(null, false, LocalArchiveMainChoice.Resolve(catalog.Manifest, link, null, false, group, installer.Id))
        };
        await store.EditAsync(edit, _ => false);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(new()), MetadataBackupReason.Manual);
        var (_, newer) = await AddLocal(root, "Newer product", "Spielearchiv/Lokal/Newer/setup.run");
        var manifest = (await store.BrowseAsync())!;
        var previous = manifest.Products.Single(product => product.Id == original.Product);
        File.WriteAllText(Path.Combine(store.ArchiveFolder,LocalArchiveManifest.MetadataDirectory,LocalArchiveStore.ManifestName),
            JsonSerializer.Serialize(manifest with { Products=manifest.Products.Where(product => product.Id != original.Product).ToArray(),
                Files=manifest.Files.Where(file => !previous.Packages.Any(package => package.Entry==file.Path)).ToArray() },LocalArchiveManifest.Json));
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath,new(),false));
        Assert.Equal(1,await service.RestoreProviderMetadataAsync(review,new(),false));
        var restored=(await store.BrowseAsync())!;
        var restoredPackage = Assert.Single(Assert.Single(restored.Products, product => product.Id == original.Product).Packages);
        Assert.Equal(installer.Id, restoredPackage.Id);
        Assert.Equal(link, restoredPackage.GameLink);
        Assert.Contains(restored.Products,product=>product.Id==newer.Product);
        Assert.Equal(2,restored.Products.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28K13_SelectiveLocalRestoreUsesTheLiveGroupAssignment(bool matching)
    {
        using var root = new TemporaryDirectory();
        var (store, first) = await AddLocal(root);
        var x = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, "library-x")!;
        var y = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, "library-y")!;
        var secondFile = root.CreateFile("Spielearchiv/Lokal/Close Combat I/second.run", "#!/bin/sh\nexit 0\n");
        var second = await store.ImportAsync(new(await store.InspectAsync(secondFile), [], first.Product, "Two versions",
            LocalArchivePackageType.MainGame, "Second", "2.0", "en", true, x));
        var (_, independent) = await AddLocal(root, "Independent", "Spielearchiv/Lokal/Independent/setup.run");
        var current = (await store.CatalogAsync())!;
        var group = current.Index.Products[first.Product];
        var package = group.Packages.Single(entry => entry.Id == first.Package);
        await store.EditAsync(new(new(current.Manifest.Archive, group.Id, package.Id), group, package,
            group.Id, group.Title, package.Name, package.Type, package.Version, package.Language) { GameLink = x }, _ => false);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(new()), MetadataBackupReason.Manual);
        var manifest = (await store.BrowseAsync())!;
        var live = manifest with { Products = manifest.Products.Where(product => product.Id != independent.Product).Select(product =>
            product.Id != group.Id ? product : product with { Packages = product.Packages.Where(entry => entry.Id != second.Package)
                .Select(entry => entry with { GameLink = matching ? x : y }).ToArray() }).ToArray() };
        var referenced = live.Products.SelectMany(product => product.Packages.Select(entry => entry.Entry)).ToHashSet();
        live = live with { Files = live.Files.Where(file => referenced.Contains(file.Path)).ToArray() };
        var path = Path.Combine(store.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        File.WriteAllText(path, JsonSerializer.Serialize(live, LocalArchiveManifest.Json));
        var preview = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, new(), false));
        Assert.Equal(matching ? ProviderRestoreState.Recoverable : ProviderRestoreState.AssignmentConflict,
            preview.Review.Entries.Single(entry => entry.Id == second.Package).State);
        Assert.Equal(matching ? 2 : 1, await service.RestoreProviderMetadataAsync(preview, new(), false));
        var reopened = (await new LocalArchiveStore(root.RootPath).CatalogAsync())!;
        Assert.Equal(matching ? x : y, reopened.Index.Products[first.Product].Packages.Single(entry => entry.Id == first.Package).GameLink);
        Assert.Equal(matching, reopened.Index.Products[first.Product].Packages.Any(entry => entry.Id == second.Package));
        Assert.True(File.Exists(secondFile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28K14_OldItchLayoutDoesNotDisableIndependentBackupSections(bool readable)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var published = await Publish(root, store, settings, target, 10, 1, "historical");
        var (local, added) = await AddLocal(root);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.ItchArchive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.LocalArchive.Status);
        using (var zip = ZipFile.Open(backup.FilePath, ZipArchiveMode.Update))
        {
            var section = JsonNode.Parse(Read(zip, MetadataBackupService.ItchSectionName))!.AsObject();
            var receipt = section["Manifest"]!["Packages"]![0]!.AsObject();
            receipt["PackagePath"] = readable ? "Games/" + published.Receipt.PackagePath :
                $"Games/Historical-10/{published.Receipt.Generation:N}/package.zip";
            receipt["ReadablePath"] = readable;
            var payload = section.ToJsonString();
            Replace(zip, MetadataBackupService.ItchSectionName, payload);
            var outer = JsonNode.Parse(Read(zip, "backup-manifest.json"))!.AsObject();
            outer["itchSha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
            Replace(zip, "backup-manifest.json", outer.ToJsonString());
        }

        var listed = Assert.Single(await service.GetBackupsAsync());
        Assert.True(listed.IsValid);
        Assert.Equal(MetadataArchiveBackupStatus.Legacy, listed.ItchArchive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, listed.LocalArchive.Status);
        Assert.Null(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, true));
        Assert.NotNull(await service.ReadBackupAsync(backup.FilePath));
        var localManifest = Path.Combine(local.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        File.Delete(localManifest);
        var reviewed = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, settings, false));
        Assert.True(reviewed.Review.CanApply);
        Assert.Equal(1, await service.RestoreProviderMetadataAsync(reviewed, settings, false));
        Assert.Equal(added.Package, Assert.Single(Assert.Single((await local.BrowseAsync())!.Products).Packages).Id);
        Assert.Single(store.Browse(settings).Packages);
    }

    [Fact]
    public async Task F27_HistoricalLocalManifestRestoresOnlyAfterActualEvidence()
    {
        using var root=new TemporaryDirectory();var (store,added)=await AddLocal(root);
        var path=Path.Combine(store.ArchiveFolder,LocalArchiveManifest.MetadataDirectory,LocalArchiveStore.ManifestName);
        var original=(await store.BrowseAsync())!;
        var historic=original with{Version=LocalArchiveManifest.LegacyVersion,Files=original.Files.Select(file=>file with{RecordedStamp=null,ParentIdentity=null,Observation=null,CheckedAt=null}).ToArray()};
        File.WriteAllText(path,JsonSerializer.Serialize(historic,LocalArchiveManifest.Json));
        var service=new MetadataBackupService(root.RootPath);var backup=await service.CreateBackupAsync(Content(new()),MetadataBackupReason.Manual);
        File.Delete(path);var review=Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath,new(),false));
        Assert.Equal(1,await service.RestoreProviderMetadataAsync(review,new(),false));
        var actual=(await store.BrowseAsync())!;Assert.Equal(added.Package,actual.Products.Single().Packages.Single().Id);
        Assert.NotNull(actual.Files.Single().RecordedStamp);
    }

    [Fact]
    public async Task F27_V2GogSectionRemainsReadableWithoutNewProviderSections()
    {
        using var root=new TemporaryDirectory();var gog=GogArchiveBackupTests.MakeFixture(root);
        var service=gog.Service;
        var backup=await service.CreateBackupAsync(Content(gog.Settings),MetadataBackupReason.Manual);
        using(var zip=ZipFile.Open(backup.FilePath,ZipArchiveMode.Update))
        {
            var manifest=JsonNode.Parse(Read(zip,"backup-manifest.json"))!.AsObject();manifest["formatVersion"]=2;
            foreach(var key in new[]{"itchStatus","itchSha256","localStatus","localSha256"})manifest.Remove(key);
            Replace(zip,"backup-manifest.json",manifest.ToJsonString());
        }
        var info=Assert.Single(await service.GetBackupsAsync());Assert.True(info.IsValid);
        Assert.Equal(MetadataArchiveBackupStatus.Complete,info.Archive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Legacy,info.ItchArchive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.Legacy,info.LocalArchive.Status);
        Assert.NotNull(await service.PreviewArchiveRestoreAsync(backup.FilePath,gog.Settings));
    }

    [Fact]
    public async Task F27_DisconnectedCommonArchiveStillProducesValidProfileBackup()
    {
        using var root = new TemporaryDirectory();
        var archive = root.GetPath("Shared archive");
        var settings = GameArchiveConfiguration.Confirm(new(), archive, root.RootPath, false);
        var service = new MetadataBackupService(root.RootPath);
        var complete = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.True(complete.IsComplete);
        Directory.Move(archive, root.GetPath("Offline archive"));

        var partial = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.True(partial.IsValid);
        Assert.False(partial.IsComplete);
        Assert.Equal(MetadataArchiveBackupStatus.VolumeMissing, partial.Archive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.VolumeMissing, partial.ItchArchive.Status);
        Assert.Equal(MetadataArchiveBackupStatus.VolumeMissing, partial.LocalArchive.Status);
        Assert.Equal("[]", (await service.ReadBackupAsync(partial.FilePath)).LibraryJson);
        Assert.True(File.Exists(complete.FilePath));
        Assert.False(Directory.Exists(archive));
    }

    [Fact]
    public async Task F27_PrivateMount_ReadOnlyBackupDestinationKeepsPreviousZip()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var service = new MetadataBackupService(root.RootPath);
        Directory.CreateDirectory(service.BackupDirectory);
        GogArchiveManifestTests.MountCommand("mount", "--bind", service.BackupDirectory, service.BackupDirectory);
        try
        {
            var backup = await service.CreateBackupAsync(Content(new()), MetadataBackupReason.Manual);
            var original = File.ReadAllBytes(backup.FilePath);
            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,ro", service.BackupDirectory);
            await Assert.ThrowsAnyAsync<IOException>(() => service.CreateBackupAsync(Content(new()), MetadataBackupReason.Manual));
            Assert.Equal(original, File.ReadAllBytes(backup.FilePath));
            Assert.Single(Directory.GetFiles(service.BackupDirectory, "*.zip"));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", service.BackupDirectory); }
    }

    [Fact]
    public async Task F27_LocalRestorePreservesEditedVersionAndRemovedGameLink()
    {
        using var root = new TemporaryDirectory();
        var link = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Itch, Guid.NewGuid(), "18", "Synthetic target")!;
        var (store, added) = await AddLocal(root, link: link);
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(new()), MetadataBackupReason.Manual);
        var before = (await store.CatalogAsync())!;
        var product = before.Manifest.Products.Single();
        var package = product.Packages.Single();
        Assert.Equal(link, package.GameLink);
        var edit = new LocalArchivePackageEdit(new(before.Manifest.Archive, added.Product, added.Package), product,
            package, product.Id, product.Title, package.Name, package.Type, "2.0", package.Language)
        { GameLink = null };
        await store.EditAsync(edit, _ => false);
        var review = Assert.IsType<PreparedProviderRestore>(await service.PreviewProviderRestoreAsync(backup.FilePath, new(), false));
        Assert.False(review.Review.CanApply);
        Assert.Equal(ProviderRestoreState.Protected, Assert.Single(review.Review.Entries).State);
        var updated = (await store.BrowseAsync())!.Products.Single().Packages.Single();
        Assert.Equal("2.0", updated.Version);
        Assert.Null(updated.GameLink);
        Assert.Equal(package.Id, updated.Id);
    }

    private static byte[] Read(ZipArchive zip, string name)
    {
        using var input = zip.GetEntry(name)!.Open();
        using var result = new MemoryStream();
        input.CopyTo(result);
        return result.ToArray();
    }

    private static void Replace(ZipArchive zip, string name, string content)
    {
        zip.GetEntry(name)!.Delete();
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(content);
    }
}
