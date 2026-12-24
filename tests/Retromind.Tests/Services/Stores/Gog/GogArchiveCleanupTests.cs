using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task F28G_DlcUsesTheExistingSetScopedBaseDirectory(bool setScoped, bool collision)
    {
        using var fixture = new Fixture();
        var main = await fixture.AdoptInPlace(explicitBinding: setScoped);
        var original = Assert.Single((await fixture.Store.LoadAsync(fixture.Settings)).Assignments);
        var foreign = fixture.Root.CreateFile("Archive/" + original.RelativePath + (collision ? "/expansion.sh" : "/foreign.sh"), "unrelated");
        var product = new GogArchiveProduct("22", "Expansion", original.ProductId);
        var plan = await fixture.Store.PlanDirectoryAsync(fixture.Settings, product, implicitDestination: true);
        Assert.Equal(new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.BaseProduct, original.RelativePath), plan);

        var dlc = await fixture.Publish(product.Id, "1.0", "expansion", platform: GogInstallPlatform.Linux,
            parent: original.ProductId, installerFileName: "expansion.sh");
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Equal(original, overview.Manifest.Assignments.Single(a => a.ProductId == original.ProductId));
        var assignment = overview.Manifest.Assignments.Single(a => a.ProductId == product.Id);
        Assert.False(assignment.HasDirectoryScope);
        Assert.Equal(new GogArchiveInstallerReference(dlc.SourceDirectory, "expansion.sh"), Assert.Single(assignment.BoundInstallers));
        Assert.Equal(!collision, original.RelativePath == dlc.SourceDirectory);
        Assert.Equal("unrelated", File.ReadAllText(foreign));
        Assert.Equal("original", File.ReadAllText(fixture.PartPath(main)));
        Assert.Empty(overview.Issues);
        Assert.Equal(2, overview.Receipts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28G_FirstDlcPublicationResumesTheExactSetAfterInterruption(bool afterRegistration)
    {
        using var fixture = new Fixture();
        await fixture.AdoptInPlace(explicitBinding: true);
        var original = Assert.Single((await fixture.Store.LoadAsync(fixture.Settings)).Assignments);
        var interrupted = new GogArchiveManifestStore((step, target) =>
        {
            if (!afterRegistration && step == GogArchiveManifestCheckpoint.BeforeRename && target == GogArchiveManifest.FileName)
                throw new IOException("Interrupted before the new explicit assignment.");
        });
        await Assert.ThrowsAsync<IOException>(() => fixture.Publish("22", "1.0", "expansion", platform: GogInstallPlatform.Linux,
            parent: original.ProductId, installerFileName: "expansion.sh", publisher: interrupted,
            publicationCheckpoint: (step, _) =>
            {
                if (afterRegistration && step == GogArchivePublicationStep.PartPublished)
                    throw new IOException("Interrupted after publishing the first part.");
            }));
        var existing = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Equal(afterRegistration, existing.Manifest.Assignments.Any(entry => entry.ProductId == "22"));
        var intent = Assert.Single(existing.Issues).Pending!;
        Assert.False(intent.Assignment.HasDirectoryScope);
        var result = await fixture.Publish("22", "1.0", "expansion", platform: GogInstallPlatform.Linux,
            parent: original.ProductId, installerFileName: "expansion.sh", publisher: new GogArchiveManifestStore());
        Assert.Equal(intent.GenerationId, result.GenerationId);
        Assert.Equal(original.RelativePath, result.SourceDirectory);
        var final = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Empty(final.Issues);
        Assert.Equal(2, final.Receipts.Count);
        Assert.Equal(original, final.Manifest.Assignments.Single(entry => entry.ProductId == original.ProductId));
        Assert.Equal(intent.Assignment, final.Manifest.Assignments.Single(entry => entry.ProductId == "22"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28F_GogRollbackObservationProtectsDeferredPredecessor(bool subsequentFailure)
    {
        using var fixture = new Fixture(recordChecks: true);
        var previous = await fixture.Publish("11", "1.0", "original", platform: GogInstallPlatform.Linux);
        var replacement = await fixture.Publish("11", "2.0", "replacement", [previous], platform: GogInstallPlatform.Linux);
        var path = Path.Combine(fixture.Archive, previous.SourceDirectory, previous.Files[0].RelativePath);
        var inUse = true;
        var store = new GogArchiveManifestStore(checks: fixture.Checks, installerDirectoryInUse: (_, _) => inUse);
        await store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(path));
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"], checkStore: fixture.Checks);
        api.AddProduct("11", "Game 11", [], api.Group("linux", "en", "fixture-group", "1.0",
            api.Part("setup.sh", "original")));
        await api.SignInAsync();
        var overview = await store.LoadOverviewAsync(fixture.Settings);
        var offer = await api.Inventory.CompareArchiveAsync(store, fixture.Settings, overview, "11");
        Assert.Equal(previous.GenerationId, Assert.Single(offer.Variants).MatchingGeneration);
        if (subsequentFailure)
        {
            api.Responses["/products/11"] = () => new(System.Net.HttpStatusCode.Forbidden);
            _ = await api.Inventory.CompareArchiveAsync(store, fixture.Settings, overview, "11");
        }
        var observations = fixture.Checks.ReadOffers(GogArchiveTarget.Capture(fixture.Settings), new HashSet<string> { "11" });
        Assert.Equal(previous.GenerationId, Assert.Single(observations).MatchingGeneration);
        Assert.True(Assert.Single(observations).SucceededAt >= replacement.VerifiedUtc);
        inUse = false;
        await new GogArchiveManifestStore(checks: new GogArchiveCheckStore(fixture.Root.RootPath))
            .RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task CurrentManagedSetHasNoCleanupWarningWhenItHasNoReplacement()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        await fixture.Publish("11", "1.2", "current bytes");
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), fixture.Store);
        await model.LoadAssignments.ExecuteAsync(null);

        var current = Assert.Single(model.SelectedInstallerSets);
        Assert.Equal(GogArchiveStrings.Get("InstallerSet.Complete", "Complete"), current.InstallerStatus);
        Assert.Empty(current.CleanupDetails);
        Assert.Empty(model.SelectedInstallerCleanup);
        Assert.False(current.CleanupNeedsAttention);
        Assert.False(model.RemoveReviewedInstaller.CanExecute(null));
    }



    [Fact]
    public async Task CleanupFilterShowsReviewableSetsAndRemovalRequiresExplicitConfirmation()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var old = await fixture.Publish("11", "1.3.1.0", "older");
        var current = await fixture.Publish("11", "1.3.1.2", "current", installedRevision: old.PackageRevision);
        await fixture.Publish("11", "1.3.1.2", "other language", language: "de");
        var settings = fixture.Settings.ProtectExistingInstallers();
        string? confirmation = null;
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), message =>
            {
                confirmation = message;
                return Task.FromResult(false);
            }, fixture.Store, removalQueue: queue.Manager);
        await model.LoadAssignments.ExecuteAsync(null);

        Assert.Equal(3, model.SelectedInstallerSets.Count);
        model.CleanupFilter = model.OverviewCleanupOptions[1];
        var selected = Assert.Single(model.SelectedInstallerSets);
        Assert.Same(selected, model.SelectedOverviewGeneration);
        await model.RemovalReady;
        Assert.True(model.RemoveReviewedInstaller.CanExecute(null));
        var candidate = Assert.IsType<GogArchiveCleanupRow>(selected.Cleanup);
        Assert.Equal("1.3.1.0", selected.Version);
        Assert.Equal("1.3.1.2", candidate.Replacement!.VersionLabel);
        Assert.Equal(current.GenerationId, candidate.Replacement.GenerationId);
        model.CleanupFilter = model.OverviewCleanupOptions[0];
        Assert.Equal(3, model.SelectedInstallerSets.Count);
        Assert.Same(selected, model.SelectedOverviewGeneration);
        await model.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.Contains("setup-1.bin", confirmation);
        Assert.DoesNotContain("1.3.1.2", confirmation);
        Assert.DoesNotContain("other language", confirmation);
        Assert.All(fixture.PayloadPaths(), path => Assert.True(File.Exists(path)));
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(current)));
    }











    [Fact]
    public async Task CurrentOfferHistoricalOrDifferentGroupCannotEstablishAnEdge()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "old", platform: GogInstallPlatform.Linux);
        var other = await fixture.Publish("11", "2", "second", [old], platform: GogInstallPlatform.Linux, group: "other");
        var independent = await fixture.Publish("11", "3", "third", platform: GogInstallPlatform.Linux);
        var local = await fixture.Publish("11", "4", "local", platform: GogInstallPlatform.Linux, withChecksum: false);
        Assert.Empty(other.Replaces);
        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(preview, old).Reason);
        Assert.Equal(GogArchiveCleanupReason.NoReplacement, Find(preview, independent).Reason);
        Assert.Equal(GogArchiveCleanupReason.InsufficientEvidence, Find(preview, local).Reason);
        Assert.Equal(0, preview.PotentialBytes);
    }

    [Fact]
    public async Task AReplacementReceiptMustBeDurableBeforeItsPredecessorIsEligible()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "old");
        var receiptWrites = 0;
        var interrupted = new GogArchiveManifestStore((step, name) =>
        {
            if (step == GogArchiveManifestCheckpoint.BeforeRename &&
                name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal) && ++receiptWrites == 2)
                throw new IOException("Synthetic interruption before the replacement relationship is written.");
        });
        await Assert.ThrowsAsync<IOException>(() => fixture.Publish("11", "2", "new", [old], publisher: interrupted));
        var initial = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.False(Find(initial, old).IsCandidate);

        var retry = await fixture.Publish("11", "2", "new", [old], withCleanupConsent: false);
        Assert.Equal(fixture.Settings.GogCleanupConsent, retry.CleanupConsent);
        var renewed = GogArchiveVolume.Validate(fixture.Settings.ProtectExistingInstallers()).AllowFutureCleanup(fixture.Settings.ProtectExistingInstallers());
        var after = await fixture.Store.PreviewCleanupAsync(renewed);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(after, old).Reason);
        Assert.Equal(0, after.PotentialBytes);
    }



    [Fact]
    public async Task ACorruptReceiptAndSharedReferencesAreExcludedFromTheEstimate()
    {
        using var fixture = new Fixture();
        var previous = await fixture.Publish("11", "v1", "one");
        await fixture.Publish("11", "v2", "two", [previous]);
        var secondBinding = await fixture.AddSharedReceipt(previous);
        var shared = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.Equal(GogArchiveCleanupReason.SharedFiles, Find(shared, previous).Reason);
        Assert.Equal(0, shared.PotentialBytes);
        File.WriteAllText(secondBinding, "{");
        var corrupt = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.NotEmpty(corrupt.Overview.Issues);
        Assert.Equal(GogArchiveCleanupStatus.MetadataProblem, Find(corrupt, previous).Status);
        Assert.Equal(0, corrupt.PotentialBytes);
    }



    [Fact]
    public async Task NewAndExistingArchivesKeepAllUntilAnExplicitConfirmationAndRestoresStripIt()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var service = new SettingsService();
        var fresh = await service.LoadAsync();
        Assert.True(fresh.Downloads.GameArchiveDisabled);
        Assert.False(fresh.Downloads.GogCleanupNewProfileDefault);
        Assert.Equal(GogInstallerRetention.KeepAll, fresh.Downloads.GogRetention);
        var existing = root.CreateFile("Existing/notes.txt", "existing archive");
        var confirmExisting = GogArchiveVolume.ConfirmWithRetention(fresh.Downloads with { GogArchiveDirectory = "Existing" });
        Assert.Equal(GogInstallerRetention.KeepAll, confirmExisting.GogRetention);
        Assert.Null(confirmExisting.GogCleanupConsent);
        Assert.Equal("existing archive", File.ReadAllText(existing));
        var confirmedNew = GogArchiveVolume.ConfirmWithRetention(fresh.Downloads with
        {
            GameArchiveDisabled = false,
            FirstArchiveInstallHintPending = false,
            GogArchiveDirectory = "New"
        });
        Assert.Equal(GogInstallerRetention.KeepAll, confirmedNew.GogRetention);
        Assert.Null(confirmedNew.GogCleanupConsent);
        fresh.Downloads = confirmedNew;
        await service.SaveAsync(fresh);
        Assert.Equal(confirmedNew, (await new SettingsService().LoadAsync()).Downloads);
        var consented = GogArchiveVolume.Validate(confirmedNew).AllowFutureCleanup(confirmedNew);
        Assert.NotNull(consented.ConfirmedGogCleanupConsent);
        Assert.Null((consented with { GameArchiveDisabled = true }).ConfirmedGogCleanupConsent);
        Assert.Equal(consented, GogArchiveVolume.ConfirmWithRetention(consented));

        fresh.Downloads = consented;
        await service.RestoreJsonAsync(JsonSerializer.Serialize(fresh));
        Assert.Equal(confirmedNew, (await new SettingsService().LoadAsync()).Downloads);
        await service.SaveAsync(fresh);
        var restarted = (await new SettingsService().LoadAsync()).Downloads;
        Assert.Equal(consented, restarted);
        Assert.True(GogArchiveVolume.Validate(restarted).HasCleanupConsent(restarted));
        await service.SaveAsync(fresh); // The application fallback now contains consent.
        File.WriteAllText(root.GetPath(SettingsService.FileName), "{");
        var recovered = await new SettingsService().LoadAsync();
        Assert.Equal(confirmedNew, recovered.Downloads);
        Assert.Equal(confirmedNew, (await new SettingsService().LoadAsync()).Downloads);
    }

    [Theory]
    [InlineData("legacy default")]
    [InlineData("no explicit confirmation")]
    [InlineData("no consent")]
    [InlineData("empty consent")]
    [InlineData("different consent")]
    [InlineData("unknown retention")]
    [InlineData("different path")]
    [InlineData("different marker")]
    [InlineData("different filesystem")]
    [InlineData("missing medium")]
    public async Task MissingLegacyAndInvalidSettingsAreNormalizedWithoutLosingTheArchiveTarget(string condition)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var confirmed = GogArchiveVolume.ConfirmWithRetention(new DownloadSettings { GogArchiveDirectory = "Archive", KeepGogInstallers = true });
        var explicitlyAllowed = GogArchiveVolume.Validate(confirmed).AllowFutureCleanup(confirmed);
        var invalid = condition switch
        {
            "legacy default" => explicitlyAllowed with { GogCleanupNewProfileDefault = true },
            "no explicit confirmation" => explicitlyAllowed with { GogCleanupExplicitConfirmation = null },
            "no consent" => explicitlyAllowed with { GogCleanupConsent = null },
            "empty consent" => explicitlyAllowed with { GogCleanupConsent = Guid.Empty },
            "different consent" => explicitlyAllowed with { GogCleanupConsent = Guid.NewGuid() },
            "unknown retention" => explicitlyAllowed with { GogRetention = (GogInstallerRetention)99 },
            "different path" => explicitlyAllowed with { GogArchiveDirectory = "Another" },
            "different marker" => explicitlyAllowed with { GogArchiveIdentity = $"v1:{Guid.NewGuid():N}:-1" },
            "different filesystem" => explicitlyAllowed with { GogCleanupFileSystem = "another" },
            _ => explicitlyAllowed with { GogCleanupExplicitConfirmation = explicitlyAllowed.GogCleanupExplicitConfirmation! with { Medium = "" } }
        };
        var settings = new AppSettings { Downloads = invalid };
        var service = new SettingsService();
        await service.SaveAsync(settings);

        var diskSettings = File.ReadAllText(root.GetPath(SettingsService.FileName));
        Assert.Equal(invalid.ProtectExistingInstallers(), (await new SettingsService().LoadAsync()).Downloads);
        Assert.Equal(diskSettings, File.ReadAllText(root.GetPath(SettingsService.FileName)));
    }



    private static GogArchiveCleanupRow Find(GogArchiveCleanupPreview preview, GogArchivePackageReceipt receipt) =>
        Assert.Single(preview.Rows, row => row.Previous.GenerationId == receipt.GenerationId);

    private static async Task<(GogArchivePackageReceipt Old, GogArchivePackageReceipt Replacement)> PublishPair(Fixture fixture)
    {
        var old = await fixture.Publish("11", "1.0", "previous");
        return (old, await fixture.Publish("11", "2.0", "replacement", [old]));
    }

    private static IEnumerable<string> PartPaths(Fixture fixture, GogArchivePackageReceipt receipt) =>
        receipt.Files.Select(part => Path.Combine(fixture.Archive, receipt.SourceDirectory, part.RelativePath));

    private static void EditReceipt(Fixture fixture, GogArchivePackageReceipt receipt, Action<System.Text.Json.Nodes.JsonNode> edit)
    {
        var path = ReceiptPath(fixture, receipt);
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        edit(json);
        File.WriteAllText(path, json.ToJsonString());
    }

    private static void RemoveRecordedModes(Fixture fixture, GogArchivePackageReceipt receipt, int schema) => EditReceipt(fixture, receipt, json =>
    {
        foreach (var part in json["files"]!.AsArray()) part!["fileIdentity"]!["mode"] = null;
    });

    internal sealed class Fixture : IDisposable
    {
        internal TemporaryDirectory Root { get; }
        internal GogArchiveManifestStore Store { get; }
        internal GogArchiveCheckStore Checks { get; }
        internal DownloadSettings Settings { get; }
        internal string Archive { get; }
        private readonly EnvironmentVariableScope _environment;
        private readonly bool _ownsRoot;
        private bool _mounted;

        internal Fixture(bool useMount = false, bool enableCleanup = true, TemporaryDirectory? root = null,
            DownloadSettings? confirmed = null, bool recordChecks = false)
        {
            Root = root ?? new();
            Checks = new(Root.RootPath);
            Store = new(checks: recordChecks ? Checks : null);
            _ownsRoot = root == null;
            _environment = new EnvironmentVariableScope(("APPIMAGE", Root.GetPath("Retromind.AppImage")));
            Archive = Root.CreateDirectory("Archive");
            if (useMount)
            {
                var volume = Root.CreateDirectory("Disk");
                GogArchiveManifestTests.MountCommand("mount", "--bind", volume, Archive);
                _mounted = true;
            }
            var settings = confirmed ?? GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Archive" });
            var volumeBinding = GogArchiveVolume.Validate(settings);
            Settings = enableCleanup ? volumeBinding.AllowFutureCleanup(settings) : settings;
        }

        internal Task<GogArchiveDestination> Destination(string id, string? parent = null) =>
            Store.ResolveDestinationAsync(Settings, GogArchiveVolume.Validate(Settings), new(id, "Game " + id, parent),
                parent == null ? null : new(parent, "Game " + parent, null), default);

        internal async Task<GogArchivePackageReceipt> Publish(string id, string version, string contents,
            GogArchivePackageReceipt[]? previous = null, GogInstallPlatform platform = GogInstallPlatform.Windows,
            string language = "en", string group = "fixture-group", string? parent = null, bool withChecksum = true,
            GogArchiveManifestStore? publisher = null, bool withCleanupConsent = true,
            string? installedRevision = null, string? installerFileName = null,
            GogArchiveInstallAuthorization? installAuthorization = null, int binParts = 1, Action? afterPublication = null, bool legacyLayout = false,
            Action<GogArchivePublicationStep, string>? publicationCheckpoint = null, GogArchiveDownload? orderOverride = null,
            bool historicalReceipt = false)
        {
            var target = await Destination(id, parent);
            if (legacyLayout && parent != null)
            {
                // Historical releases used a directory-wide DLC assignment. Recreate
                // that manifest explicitly before converting the receipt to the old layout.
                var before = await Store.LoadAsync(Settings);
                if (before.Assignments.All(entry => entry.ProductId != id))
                    Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await Store.SaveAsync(Settings, before,
                        new(id, target.Product.Title, target.RelativePath, parent))).Status);
            }
            var entry = installerFileName ?? (platform == GogInstallPlatform.Windows ? "setup.exe" : "setup.sh");
            var parts = new List<(string Name, string Data)> { (entry, contents) };
            if (platform == GogInstallPlatform.Windows)
                parts.AddRange(Enumerable.Range(1, binParts).Select(number =>
                    ($"{Path.GetFileNameWithoutExtension(entry)}-{number}.bin", "part " + contents)));
            var staging = Root.CreateDirectory("staging", Guid.NewGuid().ToString("N"));
            var files = parts.Select(part =>
            {
                var bytes = Encoding.UTF8.GetBytes(part.Data);
                File.WriteAllBytes(Path.Combine(staging, part.Name), bytes);
                return new GogInstallerDownloadFile("", part.Name, bytes.Length)
                {
                    Checksum = withChecksum ? new(bytes.Length, Convert.ToHexString(MD5.HashData(bytes))) : null
                };
            }).ToArray();
            var paths = files.Select(file => Path.Combine(staging, file.FileName!)).ToArray();
            var package = new GogInstallerPackage(id, platform, target.Product.Title, version, files)
                { GroupId = group, Language = language, BaseProductId = parent };
            var order = orderOverride ?? (previous == null ? null : new GogArchiveDownload(GogArchiveTarget.Capture(Settings), new string('A', 64),
                target.Product, target.BaseProduct, target.RelativePath, platform, language, group, GogInstallerArchive.GetRevision(package),
                [.. previous.Select(r => r.GenerationId)], GogArchiveDownloadReason.UpdateVariant,
                withCleanupConsent ? Settings.CleanupConsentFor(target.Volume.ArchiveId!) : null,
                ImportedCleanupConsent: withCleanupConsent ? Settings.ConfirmedGogImportedCleanupConsent : null));
            GogArchivePackageReceipt? receipt = null;
            await (publisher ?? Store).PublishDownloadAsync(target, package, new(staging, paths[0], paths), order, null, default,
                installAuthorization: installAuthorization, publishedReceipt: value => receipt = value, checkpoint: publicationCheckpoint);
            afterPublication?.Invoke();
            var result = Assert.IsType<GogArchivePackageReceipt>(receipt);
            return legacyLayout ? GogHistoricalArchiveFixture.UseVersionsDirectory(Archive, result) : result;
        }

        internal async Task<GogArchivePackageReceipt> AdoptInPlace(string? subdirectory = null, string version = "old",
            string productId = "11", string title = "Game 11", string folder = "My custom game",
            string installer = "setup.sh", bool explicitBinding = false, GogInstallPlatform platform = GogInstallPlatform.Linux,
            string group = "fixture-group")
        {
            var source = subdirectory == null ? folder : folder + "/" + subdirectory;
            var local = Root.CreateFile("Archive/" + source + "/" + installer, "original");
            var assignment = new GogArchiveAssignment(productId, title, folder,
                InstallerSets: explicitBinding ? [new(source, installer)] : default);
            var saved = await Store.SaveAsync(Settings, await Store.LoadAsync(Settings), assignment);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
            var directory = Path.GetDirectoryName(local)!;
            using var dir = new LinuxFileSystemHelper.DirectoryHandle(directory, LinuxFileSystemHelper.ReadEntryIdentity(directory)!.Value);
            var bytes = File.ReadAllBytes(local);
            var metadata = new GogArchiveFileMetadata(null, installer, bytes.Length, Convert.ToHexString(MD5.HashData(bytes)));
            var variant = new GogArchiveVariant(platform, "en", group, version, [metadata]);
            var package = new GogArchivePackageResult(new(productId, title, null), variant, GogArchiveEvidence.Current,
                [new(installer, GogArchivePartStatus.Verified, Convert.ToHexString(SHA256.HashData(bytes)), dir.ObserveFile(installer))],
                CheckedAt: DateTimeOffset.UtcNow);
            var adopted = Store.PublishPackage(Settings, saved.Snapshot!, assignment, source, dir.Identity, package,
                () => true, default);
            Assert.Equal(GogArchiveAdoptionStatus.Saved, adopted.Status);
            return adopted.Receipt!;
        }

        internal async Task<string> AddSharedReceipt(GogArchivePackageReceipt previous, GogArchiveAssignment? binding = null)
        {
            var newAssignment = binding ?? new GogArchiveAssignment("22", "DLC 22", previous.Assignment.RelativePath, "11");
            var saved = await Store.SaveAsync(Settings, await Store.LoadAsync(Settings), newAssignment);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
            var source = Path.Combine(Archive, previous.SourceDirectory);
            using var dir = new LinuxFileSystemHelper.DirectoryHandle(source, LinuxFileSystemHelper.ReadEntryIdentity(source)!.Value);
            var variant = new GogArchiveVariant(previous.Platform, previous.Language!, previous.GroupId, previous.VersionLabel!,
                previous.Files.Select(part => new GogArchiveFileMetadata(null, part.RelativePath, part.Size, part.ProviderMd5)).ToArray());
            var result = new GogArchivePackageResult(new(newAssignment.ProductId,
                newAssignment.ProductTitle ?? previous.Assignment.ProductTitle!, newAssignment.BaseProductId),
                variant, GogArchiveEvidence.Current,
                previous.Files.Select(part => new GogArchivePartResult(part.RelativePath, GogArchivePartStatus.Verified, part.Sha256, part.FileIdentity)).ToArray());
            var adopted = Store.PublishPackage(Settings, saved.Snapshot!, newAssignment, previous.SourceDirectory, dir.Identity, result, () => true, default);
            Assert.Equal(GogArchiveAdoptionStatus.Saved, adopted.Status);
            return Path.Combine(Archive, newAssignment.RelativePath, adopted.Receipt!.FileName);
        }

        internal string PartPath(GogArchivePackageReceipt receipt) =>
            Path.Combine(Archive, receipt.SourceDirectory, receipt.Files[0].RelativePath);

        internal IEnumerable<string> PayloadPaths() => Directory.EnumerateFiles(Archive, "*", SearchOption.AllDirectories)
            .Where(file => !Path.GetFileName(file).StartsWith(".retromind-", StringComparison.Ordinal));

        internal string[] PayloadSnapshot() => PayloadPaths()
            .Select(file => Path.GetRelativePath(Archive, file) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))))
            .Order(StringComparer.Ordinal).ToArray();

        internal void Unmount(bool lazy = false)
        {
            if (_mounted)
            {
                GogArchiveManifestTests.MountCommand("umount", lazy ? ["-l", Archive] : [Archive]);
                _mounted = false;
            }
        }

        internal void Remount()
        {
            GogArchiveManifestTests.MountCommand("mount", "--bind", Root.GetPath("Disk"), Archive);
            _mounted = true;
        }

        public void Dispose()
        {
            Unmount();
            _environment.Dispose();
            if (_ownsRoot)
                Root.Dispose();
        }
    }
}
