using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Tests.TestInfrastructure;
using Retromind.Services.Stores.Gog;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static ArchiveRemovalPlan Plan(Fixture fixture, GogArchiveOverview overview, GogArchivePackageReceipt receipt) =>
        new GogArchiveManifestStore.RemovalIndex(overview).Prepare(fixture.Settings, receipt.Assignment.ProductId,
            receipt.GenerationId, _ => ArchiveUse.None);

    private static async Task<GogArchiveOverview> ReadRemovalOverview(Fixture fixture) =>
        await fixture.Store.LoadOverviewAsync(fixture.Settings, checkMissingReceipts: false);

    [Fact]
    public async Task RemovalPlan_DiplomacyIsIndependentOfOfferReplacementAndContent()
    {
        using var fixture = new Fixture(enableCleanup: false, recordChecks: true);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (old, next) = await Diplomacy(fixture, large: true);
        var overview = await ReadRemovalOverview(fixture);
        Assert.Empty(overview.Issues);
        Assert.Equal(2, overview.Receipts.Count);
        Assert.Empty(next.Replaces);
        var target = GogArchiveTarget.Capture(fixture.Settings);
        var product = old.Assignment.ProductId;
        fixture.Checks.RecordOffers(target, overview.CheckBinding!, "test-account",
            [new(product, old.Platform, old.Language, old.GroupId, old.VersionLabel, old.PackageRevision, "basis",
                [old.GenerationId], old.GenerationId, GogArchiveUpdateStatus.Current, old.VerifiedUtc, old.VerifiedUtc)]);
        Assert.Equal(old.GenerationId, Assert.Single(fixture.Checks.ReadOffers(target, new HashSet<string> { product })).MatchingGeneration);
        fixture.Checks.RecordContent(target, overview.CheckBinding!,
            [new(product, next.GenerationId, GogArchiveManifestStore.CheckReceiptKey(next), next.SourceIdentity,
                next.VerifiedUtc, next.VerifiedUtc, next.Files.Select(p => new GogArchiveCheckPart(p.RelativePath,
                    p.FileIdentity, GogArchiveIntegrityFinding.Match)).ToArray(), GogArchiveIntegrityStatus.Complete)]);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, fixture.Checks.ReadContent(target, product, next.GenerationId)?.Status);
        var payloads = PartPaths(fixture, old).Concat(PartPaths(fixture, next)).ToArray();
        using var files = new GogArchiveManifestTests.OpenMonitor(payloads);
        using var writes = new GogArchiveManifestTests.OpenMonitor(Directory.EnumerateFileSystemEntries(
            fixture.Archive, "*", SearchOption.AllDirectories).Append(fixture.Archive), writesOnly: true);
        var index = new GogArchiveManifestStore.RemovalIndex(overview);
        foreach (var receipt in new[] { old, next })
        {
            var plan = await index.PrepareAsync(fixture.Settings, product, receipt.GenerationId, _ => ArchiveUse.None);
            Assert.Equal(None, plan.Block);
            Assert.True(plan.CanPlan);
            Assert.Equal(receipt == old ? 9_792_739_577L : 10_100_790_437L, plan.ExpectedBytes);
            Assert.Equal(receipt.Files.Select(p => p.RelativePath).Order(), plan.Files.Select(p => p.Name).Order());
            Assert.Equal(4, plan.Files.Length);
            Assert.True(plan.Files[^1].EntryPoint);
            Assert.All(plan.Files, file =>
            {
                Assert.Equal(receipt != old, file.Recorded.HasMode);
                Assert.Equal(ArchiveFileState.Present, file.State);
                Assert.True(file.Exclusive);
            });
            Assert.Equal(receipt.VersionLabel, plan.Version);
            Assert.Equal(receipt.FileName, Path.GetFileName(plan.Registration));
            Assert.True(plan.Metadata.HasFlag(ArchiveMetadataWork.ReleaseEntryBinding));
        }
        Assert.False(files.HasActivity());
        Assert.False(writes.HasActivity());
        Assert.Equal(0, api.MetadataRequests);
        Assert.False(Find(await fixture.Store.PreviewCleanupAsync(fixture.Settings), old).IsCandidate);
        Assert.False(files.HasActivity());
        Assert.False(writes.HasActivity());
    }

    // Sparse files, synthetic digest fields. No read, checksum or copy of the large payloads.
    private static async Task<(GogArchivePackageReceipt Old, GogArchivePackageReceipt Next)> Diplomacy(Fixture fixture, bool large)
    {
        const string product = "1946916562";
        const string title = "Diplomacy is Not an Option";
        static string Entry(string version, string build) =>
            $"setup_diplomacy_is_not_an_option_dno_{version}_r_(64bit)_({build}).exe";
        var first = Entry("1.0.215", "95438");
        var second = Entry("1.0.223", "96099");
        var assignment = new GogArchiveAssignment(product, title, title, InstallerSets: [new(title, first), new(title, second)]);
        var directory = fixture.Root.CreateDirectory("Archive", title);
        var saved = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings), assignment);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        using var folder = new LinuxFileSystemHelper.DirectoryHandle(directory, LinuxFileSystemHelper.ReadEntryIdentity(directory)!.Value);
        return (Write(first, "dno_1.0.215_r", 9_792_739_577L, true), Write(second, "dno_1.0.223_r", 10_100_790_437L, false));

        GogArchivePackageReceipt Write(string entry, string version, long total, bool adopted)
        {
            var names = Enumerable.Range(0, 4).Select(n => n == 0 ? entry :
                Path.GetFileNameWithoutExtension(entry) + "-" + n + ".bin").ToArray();
            var parts = names.Select((name, i) =>
            {
                var path = Path.Combine(directory, name);
                using (var stream = File.Create(path)) stream.SetLength(large ? total / 4 + (i == 0 ? total % 4 : 0) : 64);
                File.SetUnixFileMode(path, (UnixFileMode)(adopted ? 420 : 384));
                var stamp = folder.ObserveFile(name)!.Value;
                return new GogArchivePartResult(name, GogArchivePartStatus.Verified, new string(adopted ? 'A' : 'B', 64),
                    stamp with { Identity = stamp.Identity with { MountId = adopted ? 43UL : 42UL } });
            }).ToArray();
            var variant = new GogArchiveVariant(GogInstallPlatform.Windows, "en", "installer_windows_en", version,
                parts.Select(p => new GogArchiveFileMetadata(null, p.Name, p.Stamp!.Value.Size, new string('A', 32))).ToArray());
            var receipt = GogArchivePackageReceipt.Create(saved.Snapshot!.ArchiveId!, assignment, title,
                new(new(product, title, null), variant, GogArchiveEvidence.Current, parts)) with
            {
                SchemaVersion = adopted ? 2 : 4, SourceIdentity = folder.Identity with { MountId = adopted ? 43UL : 42UL },
                Origin = adopted ? GogArchiveReceiptOrigin.Adopted : GogArchiveReceiptOrigin.Downloaded,
                Layout = adopted ? GogArchivePublicationLayout.Unspecified : GogArchivePublicationLayout.Flat
            };
            File.WriteAllText(ReceiptPath(fixture, receipt), JsonSerializer.Serialize(receipt, JsonSerializerOptions.Web));
            if (adopted) RemoveRecordedModes(fixture, receipt, 2);
            return receipt;
        }
    }

    [Theory]
    [InlineData("size")]
    [InlineData("same-size")]
    [InlineData("chmod")]
    [InlineData("timestamp")]
    [InlineData("replace")]
    [InlineData("symlink")]
    [InlineData("hardlink")]
    [InlineData("missing")]
    public async Task RemovalPlan_CurrentSelectionCanIncludeHistoricallyDifferentObjects(string change)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var old = await fixture.AdoptInPlace(version: "", explicitBinding: true);
        RemoveRecordedModes(fixture, old, 3);
        EditReceipt(fixture, old, json => json["versionLabel"] = null);
        var overview = await ReadRemovalOverview(fixture);
        var before = Plan(fixture, overview, old);
        Assert.Empty(overview.Issues);
        Assert.Equal(None, before.Block);
        Assert.Null(before.Version);
        var path = fixture.PartPath(old);
        using var chmodMonitor = change == "chmod" ? new GogArchiveManifestTests.OpenMonitor([path]) : null;
        switch (change)
        {
            case "size": File.AppendAllText(path, "damaged"); break;
            case "same-size": File.WriteAllText(path, "modified"); break;
            case "chmod": File.SetUnixFileMode(path, 0); break;
            case "timestamp": File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-1)); break;
            case "replace": File.Move(path, path + ".old"); File.WriteAllText(path, "original"); break;
            case "symlink": File.Move(path, path + ".old"); File.CreateSymbolicLink(path, path + ".old"); break;
            case "hardlink": GogArchiveManifestTests.MountCommand("ln", path, path + ".other"); break;
            case "missing": File.Delete(path); break;
        }
        if (change == "same-size")
        {
            var target = GogArchiveTarget.Capture(fixture.Settings);
            fixture.Checks.RecordContent(target, overview.CheckBinding!,
                [new("11", old.GenerationId, GogArchiveManifestStore.CheckReceiptKey(old), old.SourceIdentity,
                    DateTimeOffset.UtcNow, null, [new(old.Files[0].RelativePath, null, GogArchiveIntegrityFinding.Damaged)],
                    GogArchiveIntegrityStatus.Incomplete)]);
            Assert.Equal(GogArchiveIntegrityFinding.Damaged,
                fixture.Checks.ReadContent(target, "11", old.GenerationId)!.Parts.Single().Finding);
        }
        using var watch = chmodMonitor == null && File.Exists(path) ? new GogArchiveManifestTests.OpenMonitor([path]) : null;
        var after = Plan(fixture, overview, old);
        Assert.False(before.SamePreview(after));
        Assert.False((watch ?? chmodMonitor)?.HasActivity() ?? false);
        Assert.Equal(change switch
        {
            "symlink" or "hardlink" => UnsafePath, _ => None
        }, after.Block);
        if (after.CanPlan)
        {
            Assert.Equal(change == "missing" ? ArchiveFileState.Missing : ArchiveFileState.Changed, Assert.Single(after.Files).State);
            Assert.Equal(change == "missing" ? 0 : new FileInfo(path).Length, after.ExpectedBytes);
        }
    }

    [Fact]
    public async Task RemovalPlan_MissingBinsForeignFilesAndSharedParts()
    {
        using var fixture = new Fixture();
        var first = await fixture.Publish("11", "1.0", "original", binParts: 3);
        var second = await fixture.Publish("11", "2.0", "other", installerFileName: "other.exe");
        var shared = first.Files[1];
        var parts = new[] { second.Files[0], shared };
        var variant = new GogArchiveVariant(second.Platform, second.Language!, second.GroupId, "3.0", parts
            .Select(p => new GogArchiveFileMetadata(null, p.RelativePath, p.Size, p.ProviderMd5)).ToArray());
        var other = GogArchivePackageReceipt.Create(second.ArchiveId, second.Assignment, second.SourceDirectory,
            new(new("11", "Game 11", null), variant, GogArchiveEvidence.Current, parts.Select(p =>
                new GogArchivePartResult(p.RelativePath, GogArchivePartStatus.Verified, p.Sha256, p.FileIdentity)).ToArray()))
            with { Origin = GogArchiveReceiptOrigin.Adopted, SourceIdentity = second.SourceIdentity };
        File.WriteAllText(ReceiptPath(fixture, other), JsonSerializer.Serialize(other, JsonSerializerOptions.Web));
        var missing = PartPaths(fixture, first).ElementAt(2);
        File.Move(missing, missing + ".away");
        File.WriteAllText(Path.Combine(fixture.Archive, first.SourceDirectory, "setup-4.bin"), "foreign");
        var plan = Plan(fixture, await ReadRemovalOverview(fixture), first);
        Assert.Equal(None, plan.Block);
        Assert.Equal(4, plan.Files.Length);
        Assert.Single(plan.Files, file => file.State == ArchiveFileState.Missing);
        Assert.Equal(shared.RelativePath, Assert.Single(plan.Files, file => file.Shared).Name);
        Assert.Equal(first.Files[0].Size + first.Files[3].Size, plan.ExpectedBytes);
        Assert.Equal(None, await Delete(fixture, first));
        Assert.False(File.Exists(fixture.PartPath(first)));
        Assert.True(File.Exists(PartPaths(fixture, first).ElementAt(1)));
        Assert.True(File.Exists(missing + ".away"));
        Assert.Equal("foreign", File.ReadAllText(Path.Combine(fixture.Archive, first.SourceDirectory, "setup-4.bin")));
        Assert.False(File.Exists(ReceiptPath(fixture, first)));
        Assert.True(File.Exists(ReceiptPath(fixture, other)));
    }

    [Fact]
    public async Task RemovalPlan_FullySharedPackageOnlyRetiresRegistration()
    {
        using var fixture = new Fixture();
        var first = await fixture.Publish("11", "1.0", "original");
        await fixture.AddSharedReceipt(first);
        var all = Plan(fixture, await ReadRemovalOverview(fixture), first);
        Assert.True(all.CanPlan);
        Assert.Equal(0, all.ExpectedBytes);
        Assert.All(all.Files, file => Assert.True(file.Shared));
        Assert.Equal(None, await Delete(fixture, first));
        Assert.False(File.Exists(ReceiptPath(fixture, first)));
        Assert.All(PartPaths(fixture, first), path => Assert.True(File.Exists(path)));
        Assert.Single((await ReadRemovalOverview(fixture)).Receipts);
    }

    [Fact]
    public async Task RemovalPlan_RejectsStaleUnknownAndUnsafeAssignments()
    {
        using var fixture = new Fixture();
        var old = await fixture.AdoptInPlace("nested");
        var overview = await ReadRemovalOverview(fixture);
        var index = new GogArchiveManifestStore.RemovalIndex(overview);
        Assert.Equal(UnknownPackage, index.Prepare(fixture.Settings, "123", old.GenerationId, _ => ArchiveUse.None).Block);
        Assert.Equal(InUse, index.Prepare(fixture.Settings, "11", old.GenerationId, _ => ArchiveUse.QueueUnavailable).Block);
        var directory = Path.GetDirectoryName(fixture.PartPath(old))!;
        var mode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, 0);
        try { Assert.Equal(AccessDenied, Plan(fixture, overview, old).Block); }
        finally { File.SetUnixFileMode(directory, mode); }
        Directory.Move(directory, directory + ".moved");
        Assert.Equal(StaleMetadata, Plan(fixture, overview, old).Block);
        Assert.True(Plan(fixture, await ReadRemovalOverview(fixture), old).RegistrationOnly);
        Directory.CreateSymbolicLink(directory, directory + ".moved");
        Assert.Equal(UnsafePath, Plan(fixture, overview, old).Block);
        Directory.Delete(directory);
        Directory.Move(directory + ".moved", directory);
        EditReceipt(fixture, old, json => json["files"]![0]!["relativePath"] = "../outside.sh");
        Assert.Equal(StaleMetadata, Plan(fixture, overview, old).Block);
        var damaged = await ReadRemovalOverview(fixture);
        Assert.NotEmpty(damaged.Issues);
        Assert.False(Plan(fixture, damaged, old).CanPlan);
    }

    [Fact]
    public async Task RemovalPlan_DoesNotCreateLeaseAndHonoursConcurrentReaders()
    {
        using var fixture = new Fixture();
        var old = await fixture.AdoptInPlace();
        var overview = await ReadRemovalOverview(fixture);
        var leasePath = Path.Combine(fixture.Archive, GogArchiveManifest.LeaseName);
        using (var lease = File.OpenRead(leasePath))
        {
            Assert.True(LinuxFileSystemHelper.DirectoryHandle.TryTakeSharedLease(lease));
            Assert.Equal(ArchiveBusy, Plan(fixture, overview, old).Block);
        }
        Assert.Equal(None, Plan(fixture, overview, old).Block);
        File.Delete(leasePath);
        Assert.Equal(MissingLease, Plan(fixture, overview, old).Block);
        Assert.False(File.Exists(leasePath));
    }

    [Fact]
    public async Task RemovalPlan_RequiresEvidenceBeyondInodeAndPreservesModePresence()
    {
        using var fixture = new Fixture();
        var old = await fixture.AdoptInPlace();
        var stamp = old.Files[0].FileIdentity;
        var unknown = new ArchiveFileEvidence(stamp with { Mode = 0 }, false);
        var zero = unknown with { HasMode = true };
        Assert.True(unknown.Matches(stamp, ArchiveBinding.Exact));
        Assert.False(zero.Matches(stamp, ArchiveBinding.Exact));
        Assert.Equal(ArchiveFileState.Replaced, unknown.Compare(stamp, ArchiveBinding.Exact, (stamp.ChangeSeconds + 1, 0)));
        Assert.Equal(ArchiveFileState.Unproven, unknown.Compare(stamp with { Size = 0 }, ArchiveBinding.Exact, null));
        EditReceipt(fixture, old, json => json.AsObject().Remove("sourceIdentity"));
        var overview = await ReadRemovalOverview(fixture);
        Assert.Equal(None, Plan(fixture, overview, old).Block);
        File.AppendAllText(fixture.PartPath(old), "changed");
        Assert.Equal(None, Plan(fixture, overview, old).Block);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovalPlan_OnlyOutstandingHandoffsRetainDownloadedGenerations(bool pending)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "original");
        var next = await fixture.Publish("11", "2", "replacement", [old], installerFileName: "second.exe");
        var job = Completion(fixture.Settings, next, old);
        var path = fixture.Root.GetPath("queue", "queue.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save(pending ? [] : [job], isPaused: true, pendingArchiveJobs: pending ? [job] : []);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var index = new GogArchiveManifestStore.RemovalIndex(await ReadRemovalOverview(fixture));
        ArchiveRemovalPlan Preview(string generation) => index.Prepare(fixture.Settings, "11", generation, manager.GetArchiveUse);
        Assert.Equal(ArchiveUse.QueueUnavailable, Preview(old.GenerationId).Use);
        manager.Start(fixture.Settings, (_, _) => throw new InvalidOperationException("No transfer expected"));
        try
        {
            Assert.False(manager.PersistenceFailed);
            using var writes = new GogArchiveManifestTests.OpenMonitor([Path.GetDirectoryName(path)!, path], writesOnly: true);
            foreach (var generation in new[] { old.GenerationId, next.GenerationId })
            {
                var plan = Preview(generation);
                Assert.Equal(!pending, plan.CanPlan);
                Assert.Equal(pending ? ArchiveUse.Completion : ArchiveUse.None, plan.Use);
            }
            Assert.False(writes.HasActivity());
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public async Task PrivateMount_RemovalPlanMustBeRebuiltAndRejectsCopiedArchivesAndNestedMounts()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var old = await fixture.AdoptInPlace("nested");
        var overview = await ReadRemovalOverview(fixture);
        var first = Plan(fixture, overview, old);
        Assert.True(first.CanPlan);
        RemountWithSpare(fixture);
        Assert.Equal(VolumeMismatch, Plan(fixture, overview, old).Block);
        var fresh = Plan(fixture, await ReadRemovalOverview(fixture), old);
        Assert.True(fresh.CanPlan);
        Assert.False(first.SamePreview(fresh));
        var parent = Path.GetDirectoryName(fixture.PartPath(old))!;
        GogArchiveManifestTests.MountCommand("mount", "--bind", parent, parent);
        try { Assert.Equal(UnsafePath, Plan(fixture, await ReadRemovalOverview(fixture), old).Block); }
        finally { GogArchiveManifestTests.MountCommand("umount", parent); }
        fixture.Unmount();
        Assert.False(Plan(fixture, overview, old).CanPlan);
        var copy = fixture.Root.CreateDirectory("Copy");
        foreach (var file in Directory.EnumerateFiles(fixture.Root.GetPath("Disk"), "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(copy, Path.GetRelativePath(fixture.Root.GetPath("Disk"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
        GogArchiveManifestTests.MountCommand("mount", "--bind", copy, fixture.Archive);
        try { Assert.False(Plan(fixture, await ReadRemovalOverview(fixture), old).CanPlan); }
        finally { GogArchiveManifestTests.MountCommand("umount", fixture.Archive); }
    }
}
