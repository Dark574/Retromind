using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;
using ApiFixture = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveAdoptionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task TakesOverMultifilePlatformLanguageAndDlcSetsWithoutTouchingUserFiles()
    {
        using var root = new TemporaryDirectory();
        using var api = new ApiFixture(["123", "124"], ["123"]);
        var game = "Hand named";
        api.AddProduct("123", "Official", ["124"],
            api.Group("windows", "en", "en-windows", "1",
                api.Part("setup.exe", "game"), api.Part("setup-1.bin", "data")),
            api.Group("windows", "de", "de-windows", "1", api.Part("setup_de.exe", "de")),
            api.Group("linux", "en", "en-linux", "1", api.Part("setup.sh", "linux")));
        api.AddProduct("124", "DLC", [], api.Group("windows", "en", "dlc-windows", "1", api.Part("dlc.exe", "extra")));
        foreach (var (name, value) in new[]
        {
            ("setup.exe", "game"), ("setup-1.bin", "data"), ("setup_de.exe", "de"), ("setup.sh", "linux"),
            ("dlc.exe", "extra"), ("MOD.exe", "private"), ("manual.bin", "own"), ("archive.zip", "preserve")
        })
            root.CreateFile($"archive/{game}/{name}", value);
        var setup = await Prepare(root, api, new("123", "Official", game), new("124", "DLC", game, "123"));
        var before = Snapshot(root);
        var scan = await api.Inventory.ScanAsync(setup.Settings);
        Assert.Equal(before, Snapshot(root));
        Assert.Empty(ReceiptPaths(root));

        var adopted = await Adopt(api, setup);
        var saved = adopted.Items.Where(item => item.Status == GogArchiveAdoptionStatus.Saved).Select(item => item.Receipt!).ToArray();

        Assert.Equal(4, saved.Length);
        Assert.Equal(5, adopted.Metrics!.HashPasses);
        Assert.Equal(5, adopted.Metrics.InstallerOpens);
        Assert.Equal(20, adopted.Metrics.BytesRead);
        Assert.Equal(4, ReceiptPaths(root).Length);
        Assert.Equal(before, Snapshot(root));
        Assert.Contains(saved, receipt => receipt is { Platform: GogInstallPlatform.Windows, Language: "en", Files.Length: 2 });
        Assert.Contains(saved, receipt => receipt is { Platform: GogInstallPlatform.Windows, Language: "de" });
        Assert.Contains(saved, receipt => receipt is { Platform: GogInstallPlatform.Linux });
        Assert.Equal("123", Assert.Single(saved, receipt => receipt.Assignment.ProductId == "124").Assignment.BaseProductId);
        using var json = JsonDocument.Parse(File.ReadAllText(ReceiptPaths(root)[0]));
        Assert.Equal(3, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.False(json.RootElement.TryGetProperty("deletionAuthorized", out _));
    }

    [Fact]
    public async Task GenerationsWithIdenticalLabelsCoexistAndExactContentIsIdempotent()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        const string folder = "My game";
        root.CreateFile($"archive/{folder}/History/setup.sh", "original");
        root.CreateFile($"archive/{folder}/Latest/setup.sh", "new");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", null, folder));
        var first = Saved(await Adopt(api, setup));
        api.AddProduct("123", "Game", [], api.Group("linux", "en", "main", "same-label", api.Part("setup.sh", "new")));
        var second = Saved(await Adopt(api, setup));

        Assert.NotEqual(first.GenerationId, second.GenerationId);
        Assert.Equal(first.VersionLabel, second.VersionLabel);
        Assert.Equal(first.Assignment, second.Assignment);
        Assert.Equal(2, ReceiptPaths(root).Length);

        var retry = await Adopt(api, setup);
        Assert.Single(retry.Items, item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded);
        Assert.DoesNotContain(retry.Items, item => item.Status == GogArchiveAdoptionStatus.Saved);
        Assert.Equal(2, ReceiptPaths(root).Length);
    }

    [Fact]
    public async Task LegacyPayloadIsRestrictedAndKeepsItsOriginalRevisionWithoutGuessedVariants()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("current");
        const string folder = "Old release";
        const string historical = "ancient";
        root.CreateFile($"archive/{folder}/setup.sh", historical);
        var revision = new string('A', 64);
        var legacy = new GogInstallerPayload(1, revision,
            [new("setup.sh", historical.Length, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(historical))))]);
        root.CreateFile($"archive/{folder}/.retromind-gog-123-linux-{revision}", string.Empty);
        var legacyPath = root.CreateFile($"archive/{folder}/.retromind-gog-payload-v1-{revision}.json", JsonSerializer.Serialize(legacy));
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", null, folder));
        var priorBytes = await File.ReadAllBytesAsync(legacyPath);
        var previous = await api.Inventory.ScanAsync(setup.Settings);
        var selected = Assert.Single(previous.Directories.Single(dir => dir.RelativePath == folder).Packages,
            package => package.Evidence == GogArchiveEvidence.Historical);
        Assert.Contains(previous.Directories.Single(dir => dir.RelativePath == folder).Packages,
            package => package.Evidence == GogArchiveEvidence.DifferentFromCurrent);
        Assert.Empty(ReceiptPaths(root));

        var adopted = await Adopt(api, setup, new(folder, selected));
        var receipt = Saved(adopted);

        Assert.Equal(GogArchiveManagement.HistoricalRestricted, receipt.Management);
        Assert.Null(receipt.Language);
        Assert.Null(receipt.GroupId);
        Assert.Null(receipt.VersionLabel);
        Assert.Equal(revision, receipt.PackageRevision);
        Assert.Equal(legacy.Revision, receipt.PayloadRevision);
        Assert.Equal(priorBytes, await File.ReadAllBytesAsync(legacyPath));
        Assert.Equal(1, adopted.Metrics!.HashPasses);
    }

    [Fact]
    public async Task BulkRejectsAmbiguousAndIncompletePackagesAndManualMappingIsInsufficient()
    {
        using var root = new TemporaryDirectory();
        using var api = new ApiFixture(["100", "123", "124"], ["100", "123", "124"]);
        var duplicate = api.Part("setup.exe", "common");
        api.AddProduct("100", "Good", [], api.Group("linux", "en", "single", "same-label", api.Part("game.sh", "good")));
        api.AddProduct("123", "Ambiguous", [], api.Group("windows", "en", "first", "1", duplicate),
            api.Group("windows", "de", "second", "1", duplicate));
        api.AddProduct("124", "Missing part", [], api.Group("windows", "en", "multi", "1", api.Part("setup.exe", "x"),
            api.Part("setup-1.bin", "missing")));
        root.CreateFile("archive/Good/game.sh", "good");
        root.CreateFile("archive/Ambiguous/setup.exe", "common");
        root.CreateFile("archive/Missing part/setup.exe", "x");
        root.CreateFile("archive/Unknown/MOD.exe", "private");
        var setup = await Prepare(root, api, new("100", "Good", "Good"), new("123", null, "Ambiguous"),
            new("124", "Missing part", "Missing part"), new("125", null, "Unknown"));

        var result = await Adopt(api, setup);

        Assert.Equal("100", Saved(result).Assignment.ProductId);
        Assert.Contains(result.Items, item => item.ProductId == "123" && item.Status == GogArchiveAdoptionStatus.Rejected);
        Assert.Contains(result.Items, item => item.ProductId == "124" && item.Status == GogArchiveAdoptionStatus.Rejected);
        Assert.Single(ReceiptPaths(root));
        Assert.Equal("private", await File.ReadAllTextAsync(root.GetPath("archive", "Unknown", "MOD.exe")));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("symlink")]
    [InlineData("hardlink")]
    public async Task LaterExplicitTakeoverDoesNotTrustACompletedInventory(string condition)
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        var path = root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var scan = await api.Inventory.ScanAsync(setup.Settings);
        var old = Assert.Single(scan.Directories.Single(row => row.RelativePath == "Game").Packages);
        var writeTime = File.GetLastWriteTimeUtc(path);
        if (condition == "changed")
        {
            await File.WriteAllTextAsync(path, "edit");
            File.SetLastWriteTimeUtc(path, writeTime);
        }
        else
        {
            File.Delete(path);
            var external = root.CreateFile("outside/setup.sh", "game");
            if (condition == "symlink")
                File.CreateSymbolicLink(path, external);
            else
                Link(external, path);
        }

        var adopted = await Adopt(api, setup, new("Game", old));

        Assert.DoesNotContain(adopted.Items, item => item.Status == GogArchiveAdoptionStatus.Saved);
        Assert.Empty(ReceiptPaths(root));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("assignment")]
    [InlineData("volume")]
    public async Task LastVerificationRejectsSwapBeforePublication(string change)
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        var path = root.CreateFile("archive/Game/setup.sh", "game");
        root.CreateDirectory("archive", "Other");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        using var alreadyVerified = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new InlineProgress<GogArchiveInventoryProgress>(value =>
        {
            // Pause after the first actual data read, while there is no publication lease yet.
            if (value.BytesRead > 0 && !alreadyVerified.IsSet)
            {
                alreadyVerified.Set();
                blocked.SetResult();
                resume.Wait(TimeSpan.FromSeconds(10));
            }
        });
        var adoption = api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null, scanProgress: progress);
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (change == "file")
            {
                var oldTime = File.GetLastWriteTimeUtc(path);
                File.Move(path, root.GetPath("previous-installer"));
                await File.WriteAllTextAsync(path, "game");
                File.SetLastWriteTimeUtc(path, oldTime);
            }
            else if (change == "assignment")
            {
                await GogArchiveManifestTests.Save(setup.Store, setup.Settings, setup.Snapshot, new("123", "Changed", "Other"));
            }
            else
            {
                Directory.Move(root.GetPath("archive"), root.GetPath("disconnected"));
                root.CreateDirectory("archive", "Game");
            }
        }
        finally { resume.Set(); }
        var result = await adoption;

        Assert.DoesNotContain(result.Items, item => item.Status == GogArchiveAdoptionStatus.Saved);
        if (change == "assignment")
            Assert.Contains(result.Items, item => item.Status == GogArchiveAdoptionStatus.StaleAssignment);
        Assert.Empty(ReceiptPaths(root));
    }

    [Theory]
    [InlineData("BeforeFileSync", false)]
    [InlineData("BeforeRename", false)]
    [InlineData("BeforeDirectorySync", true)]
    public async Task PublicationFaultIsReportedAndCanBeRetried(string phase, bool alreadyPublished)
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", null, "Game"));
        var interfering = new GogArchiveManifestStore((eventName, target) =>
        {
            if (eventName.ToString() == phase && target.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                throw new IOException("Synthetic package I/O failure.");
        });
        var outcome = await Adopt(api, setup with { Store = interfering });

        Assert.Equal(alreadyPublished ? GogArchiveAdoptionStatus.Uncertain : GogArchiveAdoptionStatus.Failed,
            Assert.Single(outcome.Items).Status);
        Assert.Equal(alreadyPublished ? 1 : 0, ReceiptPaths(root).Length);
        var retry = await Adopt(api, setup);
        Assert.Equal(alreadyPublished ? GogArchiveAdoptionStatus.AlreadyRecorded : GogArchiveAdoptionStatus.Saved,
            Assert.Single(retry.Items).Status);
        Assert.Single(ReceiptPaths(root));
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("unknown")]
    [InlineData("foreign")]
    [InlineData("conflicting")]
    public async Task ProtectedReceiptNamesAreNeverOverwritten(string kind)
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", null, "Game"));
        string path;
        string original;
        if (kind is "foreign" or "conflicting")
        {
            var valid = Saved(await Adopt(api, setup));
            var text = await File.ReadAllTextAsync(Assert.Single(ReceiptPaths(root)));
            path = root.GetPath("archive", "Game", GogArchivePackageReceipt.Prefix + "user.json");
            original = kind == "foreign" ? text.Replace(valid.ArchiveId, Guid.NewGuid().ToString("N"), StringComparison.Ordinal) : text;
        }
        else
        {
            path = root.GetPath("archive", "Game", GogArchivePackageReceipt.Prefix + "user.json");
            original = kind == "unknown" ? """{"schemaVersion": 99}""" : "User file with reserved-looking name";
        }
        await File.WriteAllTextAsync(path, original);

        var result = await Adopt(api, setup);

        Assert.Contains(result.Items, item => item.Status == GogArchiveAdoptionStatus.InvalidMetadata);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task CancelDuringHashKeepsCompletedReceiptsAndContinuationDoesNotOpenThemAgain()
    {
        using var root = new TemporaryDirectory();
        using var api = new ApiFixture(["123", "124"], ["123", "124"]);
        var large = new string('b', 512 * 1024);
        api.AddProduct("123", "A", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", "a")));
        api.AddProduct("124", "B", [], api.Group("linux", "en", "two", "1", api.Part("setup.sh", large)));
        root.CreateFile("archive/A/setup.sh", "a");
        root.CreateFile("archive/B/setup.sh", large);
        var setup = await Prepare(root, api, new("123", "A", "A"), new("124", "B", "B"));
        using var stop = new CancellationTokenSource();
        var completed = false;
        long cancelledAfter = 0;
        var interrupted = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null,
            scanProgress: new InlineProgress<GogArchiveInventoryProgress>(state =>
            {
                if (completed && state.BytesRead > 1)
                {
                    cancelledAfter = state.BytesRead;
                    stop.Cancel();
                }
            }),
            progress: new InlineProgress<GogArchiveAdoptionItem>(item =>
            {
                if (item.Status == GogArchiveAdoptionStatus.Saved)
                    completed = true;
            }), ct: stop.Token);

        Assert.True(interrupted.Cancelled);
        Assert.InRange(cancelledAfter, 2, large.Length);
        Assert.Contains(interrupted.Items, item => item.ProductId == "123" && item.Status == GogArchiveAdoptionStatus.Saved);
        Assert.Single(ReceiptPaths(root));
        var resumed = await Adopt(api, setup);
        Assert.Contains(resumed.Items, item => item.ProductId == "123" && item.Status == GogArchiveAdoptionStatus.AlreadyRecorded);
        Assert.Equal(1, resumed.Metrics!.HashPasses);
        Assert.Equal(2, ReceiptPaths(root).Length);
        output.WriteLine($"Cancelled the second set after {cancelledAfter - 1} bytes; continuation hashed only the remaining set.");
    }

    [Fact]
    public async Task AdoptionAndStaleImportPreserveAConcurrentDownloadAssignmentAndReceipt()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var unresolved = root.CreateDirectory("archive", "Unresolved");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var progress = new InlineProgress<GogArchiveInventoryProgress>(value =>
        {
            if (value.BytesRead > 0 && blocked.TrySetResult())
                resume.Wait(TimeSpan.FromSeconds(10));
        });

        var adoption = api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null, scanProgress: progress);
        string published;
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            const string data = "new game";
            var package = new GogInstallerPackage("456", GogInstallPlatform.Linux, "New game", "1",
                [new GogInstallerDownloadFile("", "setup.sh", data.Length)
                {
                    Checksum = new(data.Length, Convert.ToHexString(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(data))))
                }]) { Language = "en", GroupId = "linux" };
            var file = root.CreateFile("staging/setup.sh", data);
            var volume = GogArchiveVolume.Validate(setup.Settings);
            var target = await setup.Store.ResolveDestinationAsync(setup.Settings, volume, new("456", "New game", null), null, default);
            published = await setup.Store.PublishDownloadAsync(target, package, new(root.GetPath("staging"), file, [file]),
                null, null, default);

            var stale = await setup.Store.AddImportAssignmentsAsync(setup.Settings, setup.Snapshot,
                [new(new("789", "Unresolved", "Unresolved"), LinuxFileSystemHelper.ReadEntryIdentity(unresolved))],
                () => true, default);
            Assert.Equal(GogArchiveManifestWriteStatus.Stale, stale.Status);
        }
        finally { resume.Set(); }
        var result = await adoption;

        Assert.Equal(GogArchiveAdoptionStatus.Saved, Assert.Single(result.Items).Status);
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(new[] { "123", "456" }, overview.Manifest.Assignments.Select(assignment => assignment.ProductId));
        Assert.Equal(GogArchiveReceiptOrigin.Downloaded, Assert.Single(overview.Receipts, item => item.Assignment.ProductId == "456").Origin);
        Assert.Equal(GogArchiveReceiptOrigin.Adopted, Assert.Single(overview.Receipts, item => item.Assignment.ProductId == "123").Origin);
        Assert.Equal("new game", File.ReadAllText(Path.Combine(published, "setup.sh")));
        Assert.Equal("game", File.ReadAllText(root.GetPath("archive/Game/setup.sh")));
    }

    [Fact]
    public async Task CancellationImmediatelyBeforePublicationLeavesNoReceipt()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", null, "Game"));
        using var stop = new CancellationTokenSource();
        var store = new GogArchiveManifestStore((phase, target) =>
        {
            if (phase == GogArchiveManifestCheckpoint.BeforeRename &&
                target.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                stop.Cancel();
        });
        var cancelled = await api.Inventory.AdoptAsync(store, setup.Settings, setup.Snapshot, null, ct: stop.Token);

        Assert.True(cancelled.Cancelled);
        Assert.Empty(ReceiptPaths(root));
        Assert.False(Directory.EnumerateFiles(root.GetPath("archive", "Game"), "*.tmp").Any());
        Assert.Equal("123", Assert.Single((await setup.Store.LoadAsync(setup.Settings)).Assignments).ProductId);
    }

    [Fact]
    public async Task AlreadyStaleSnapshotStopsBeforeCatalogOrPayloadReads()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        var installerPath = root.CreateFile("archive/Game/setup.sh", "game");
        root.CreateDirectory("archive", "Updated");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", null, "Game"));
        await GogArchiveManifestTests.Save(setup.Store, setup.Settings, setup.Snapshot, new("123", null, "Updated"));
        using var monitor = new GogArchiveManifestTests.OpenMonitor([installerPath]);

        var result = await Adopt(api, setup);

        Assert.Equal(GogArchiveAdoptionStatus.StaleAssignment, Assert.Single(result.Items).Status);
        Assert.Null(result.Metrics);
        Assert.Equal(0, api.MetadataRequests);
        Assert.False(monitor.HasActivity());
        Assert.Empty(ReceiptPaths(root));
    }

    [Fact]
    public async Task RecoveryIsReadOnlyUntilExplicitChoiceAndNeverRestoresOtherProposals()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/First/setup.sh", "game");
        root.CreateFile("archive/Corrected/setup.sh", "game");
        root.CreateDirectory("archive", "Manual only");
        var setup = await Prepare(root, api, new("123", "Game", "First"), new("555", "Manual", "Manual only"));
        Saved(await Adopt(api, setup));
        setup = setup with { Snapshot = await GogArchiveManifestTests.Save(setup.Store, setup.Settings, setup.Snapshot,
            new("123", "Game", "Corrected")) };
        Saved(await Adopt(api, setup));
        var removed = await setup.Store.RemoveAsync(setup.Settings, setup.Snapshot, "123");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, removed.Status);
        Assert.Empty((await setup.Store.PlanRecoveryAsync(setup.Settings)).Proposals);
        File.Delete(GogArchiveManifestTests.Primary(root));
        var before = Snapshot(root);

        var plan = await setup.Store.PlanRecoveryAsync(setup.Settings);

        Assert.Equal(before, Snapshot(root));
        Assert.False(File.Exists(GogArchiveManifestTests.Primary(root)));
        Assert.Equal(2, plan.Proposals.Count);
        Assert.All(plan.Proposals, proposal => Assert.True(proposal.Conflicting));
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked,
            (await setup.Store.RestoreFromPackagesAsync(setup.Settings, plan, [])).Status);
        Assert.Equal(GogArchiveManifestWriteStatus.InvalidAssignment,
            (await setup.Store.RestoreFromPackagesAsync(setup.Settings, plan, plan.Proposals.Select(p => p.Assignment).ToArray())).Status);
        var chosen = Assert.Single(plan.Proposals, proposal => proposal.Assignment.RelativePath == "Corrected");
        var restored = await setup.Store.RestoreFromPackagesAsync(setup.Settings, plan, [chosen.Assignment]);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        Assert.Equal(chosen.Assignment, Assert.Single(restored.Snapshot!.Assignments));
        Assert.Equal(before, GogArchiveBackupTests.WithoutNewAuthoritySnapshot(Snapshot(root)));
    }

    [Fact]
    public async Task MovedArchiveRecoveryAndReceiptListingDoNotOpenPayloads()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        root.CreateFile("archive/Game/MOD.exe", "user");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var first = Saved(await Adopt(api, setup));
        var originalReceipt = await File.ReadAllTextAsync(Assert.Single(ReceiptPaths(root)));
        root.CreateFile("archive/Other/" + GogArchivePackageReceipt.Prefix + "foreign.json",
            originalReceipt.Replace(first.ArchiveId, Guid.NewGuid().ToString("N"), StringComparison.Ordinal));
        root.CreateFile("archive/Other/" + GogArchivePackageReceipt.Prefix + "future.json", """{"schemaVersion": 99}""");
        root.CreateFile("archive/Other/" + GogArchivePackageReceipt.Prefix + "broken.json", "{");
        File.Delete(GogArchiveManifestTests.Primary(root));
        Directory.Move(root.GetPath("archive"), root.GetPath("Moved"));
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = root.GetPath("Moved") });
        var installerPath = root.GetPath("Moved", "Game", "setup.sh");
        using var observe = new GogArchiveManifestTests.OpenMonitor([installerPath, root.GetPath("Moved", "Game", "MOD.exe")]);

        var plan = await setup.Store.PlanRecoveryAsync(settings);
        Assert.Equal(first.ArchiveId, plan.Snapshot.ArchiveId);
        Assert.Equal(first.Assignment, Assert.Single(plan.Proposals).Assignment);
        Assert.Equal(new[]
        {
            GogArchiveReceiptProblem.Damaged, GogArchiveReceiptProblem.UnsupportedVersion, GogArchiveReceiptProblem.ForeignArchive
        }.Order(), plan.Issues.Select(issue => issue.Problem).Order());
        var restored = await setup.Store.RestoreFromPackagesAsync(settings, plan, [first.Assignment]);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        var index = await setup.Store.ReadPackagesAsync(settings, restored.Snapshot!);
        Assert.Equal(first.GenerationId, Assert.Single(index.Receipts).GenerationId);
        Assert.False(observe.HasActivity());
        _ = await File.ReadAllTextAsync(installerPath);
        Assert.True(observe.HasActivity());
    }

    [Fact]
    public async Task ResumingPendingVerificationRequiresConsentAndPublishesAReceiptForRecovery()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var accept = false;
        var confirmations = 0;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => { confirmations++; return Task.FromResult(accept); });
        await Execute(model.LoadAssignments);
        model.OpenLocalImport.Execute(null);
        await Execute(model.ResumeImport);
        Assert.Equal(1, confirmations);
        Assert.Empty(ReceiptPaths(root));
        accept = true;
        await Execute(model.ResumeImport);
        Assert.Equal(2, confirmations);
        Assert.Single(ReceiptPaths(root));
        Assert.NotNull(model.LastImportVerification);
        await Execute(model.OpenRecovery);
        Assert.Equal("1", model.RecoveryRecordedSets);
        Assert.Empty(model.RecoveryRows);

        static async Task Execute(CommunityToolkit.Mvvm.Input.IAsyncRelayCommand command)
        {
            Task? task = null;
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                Assert.True(command.CanExecute(null));
                task = command.ExecuteAsync(null);
            });
            await task!.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task MeasuredCombinedTakeoverUsesOnePayloadOpenPerPartAndWritesOnlyReceipts()
    {
        using var root = new TemporaryDirectory();
        var ids = Enumerable.Range(200, 16).Select(id => id.ToString()).ToArray();
        using var api = new ApiFixture(ids, ids);
        var assignments = new List<GogArchiveAssignment>();
        long expectedBytes = 0;
        foreach (var id in ids)
        {
            var folder = "Personal " + id;
            var payload = new string('x', 256 * 1024 + int.Parse(id));
            var a = $"setup_{id}.exe";
            var b = $"setup_{id}-1.bin";
            api.AddProduct(id, "Official " + id, [], api.Group("windows", "en", "main", "1",
                api.Part(a, id), api.Part(b, payload)));
            assignments.Add(new(id, null, folder));
            root.CreateFile($"archive/{folder}/{a}", id);
            root.CreateFile($"archive/{folder}/{b}", payload);
            root.CreateFile($"archive/{folder}/mods.zip", "user");
            expectedBytes += id.Length + payload.Length;
        }
        var setup = await Prepare(root, api, assignments.ToArray());
        var before = Snapshot(root);
        var managedBefore = GC.GetTotalMemory(true);
        var managedPeak = managedBefore;
        var time = Stopwatch.StartNew();

        var adopted = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null,
            scanProgress: new InlineProgress<GogArchiveInventoryProgress>(_ => managedPeak = Math.Max(managedPeak, GC.GetTotalMemory(false))));

        time.Stop();
        managedPeak = Math.Max(managedPeak, GC.GetTotalMemory(false));
        Assert.Equal(16, adopted.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        Assert.Equal(32, adopted.Metrics!.InstallerOpens);
        Assert.Equal(32, adopted.Metrics.HashPasses);
        Assert.Equal(expectedBytes, adopted.Metrics.BytesRead);
        Assert.Equal(before, Snapshot(root));
        var metadataBytes = ReceiptPaths(root).Sum(path => new FileInfo(path).Length);
        Assert.Equal(metadataBytes, adopted.Items.Sum(item => item.MetadataBytes));
        var resumed = await Adopt(api, setup);
        Assert.Equal(16, resumed.Items.Count(item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded));
        Assert.Equal(0, resumed.Metrics!.InstallerOpens);
        Assert.Equal(0, resumed.Metrics.HashPasses);
        Assert.Equal(0, resumed.Metrics.BytesRead);
        Assert.Equal(0, resumed.Items.Sum(item => item.MetadataBytes));
        output.WriteLine($"Adoption: 16 sets, 32 opens, 32 hash passes, {expectedBytes} payload bytes, {metadataBytes} metadata bytes, " +
            $"{time.Elapsed.TotalMilliseconds:F2} ms, managed memory sampled baseline={managedBefore} peak={managedPeak}. Resume: 0 payload opens and 0 metadata bytes.");
    }

    [Fact]
    public async Task PrivateMount_PackagePublicationRejectsReplacementBetweenHashingAndRename()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        var target = root.CreateDirectory("archive");
        var original = root.CreateDirectory("original");
        var replacement = root.CreateDirectory("replacement");
        root.CreateFile("original/Game/setup.sh", "game");
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, target);
        var mountedReplacement = false;
        try
        {
            var setup = await Prepare(root, api, new GogArchiveAssignment("123", null, "Game"));
            var store = new GogArchiveManifestStore((phase, name) =>
            {
                if (phase != GogArchiveManifestCheckpoint.BeforeRename ||
                    !name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                    return;
                GogArchiveManifestTests.MountCommand("mount", "--bind", replacement, target);
                mountedReplacement = true;
            });
            var result = await Adopt(api, setup with { Store = store });
            Assert.True(mountedReplacement);
            Assert.Equal(GogArchiveAdoptionStatus.StaleAssignment, Assert.Single(result.Items).Status);
            Assert.Empty(Directory.GetFileSystemEntries(replacement));
            Assert.Empty(ReceiptPaths(root));
        }
        finally
        {
            if (mountedReplacement)
                GogArchiveManifestTests.MountCommand("umount", target);
            GogArchiveManifestTests.MountCommand("umount", target);
        }
    }

    internal static ApiFixture SingleProduct(string contents)
    {
        var api = new ApiFixture(["123"], ["123"]);
        api.AddProduct("123", "Game", [], api.Group("linux", "en", "main", "same-label", api.Part("setup.sh", contents)));
        return api;
    }

    internal sealed record Context(GogArchiveManifestStore Store, DownloadSettings Settings, GogArchiveManifestSnapshot Snapshot);

    internal static async Task<Context> Prepare(TemporaryDirectory root, ApiFixture api, params GogArchiveAssignment[] assignments)
    {
        await api.SignInAsync();
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var snapshot = await store.LoadAsync(settings);
        foreach (var assignment in assignments)
            snapshot = await GogArchiveManifestTests.Save(store, settings, snapshot, assignment);
        return new(store, settings, snapshot);
    }

    internal static Task<GogArchiveAdoptionResult> Adopt(ApiFixture api, Context setup, GogArchiveAdoptionSelection? selection = null) =>
        api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, selection);

    internal static GogArchivePackageReceipt Saved(GogArchiveAdoptionResult result) =>
        Assert.IsType<GogArchivePackageReceipt>(Assert.Single(result.Items, item => item.Status == GogArchiveAdoptionStatus.Saved).Receipt);

    internal static string[] ReceiptPaths(TemporaryDirectory root) => Directory.GetFiles(root.RootPath,
        GogArchivePackageReceipt.Prefix + "*.json", SearchOption.AllDirectories);

    private static string[] Snapshot(TemporaryDirectory root) =>
        Directory.EnumerateFiles(root.GetPath("archive"), "*", SearchOption.AllDirectories)
            .Where(path => !Path.GetFileName(path).StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal) &&
                !Path.GetFileName(path).StartsWith(".retromind-archive", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root.RootPath, path) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .Order(StringComparer.Ordinal).ToArray();

    private static void Link(string source, string destination)
    {
        var start = new ProcessStartInfo("ln") { UseShellExecute = false };
        start.ArgumentList.Add(source);
        start.ArgumentList.Add(destination);
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(3000) && process.ExitCode == 0);
    }

    internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
