using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task PublishedUpdateChecksOnlyItsHistoricalMultipartPredecessor(bool enableCleanup, int schema)
    {
        using var fixture = new Fixture(enableCleanup: enableCleanup);
        var old = await fixture.Publish("11", "1.1", "previous", binParts: 2);
        var foreignLanguage = await fixture.Publish("11", "1.1", "German version", language: "de");
        var foreignPlatform = await fixture.Publish("11", "1.1", "Linux version", platform: GogInstallPlatform.Linux);
        var dlc = await fixture.Publish("22", "1.1", "DLC version", parent: "11");
        var older = await fixture.Publish("11", "1.0", "older version");
        var unrelated = new[] { foreignLanguage, foreignPlatform, dlc, older };
        var foreignReceipts = unrelated.Select(package => ReceiptPath(fixture, package))
            .ToDictionary(path => path, File.ReadAllBytes);
        var oldReceipt = WriteHistoricalModes(fixture, old, schema, old.Files[0].RelativePath, old.Files[1].RelativePath);
        var before = File.ReadAllBytes(oldReceipt);
        var attempts = new List<string>();
        var publisher = ObserveHashes(attempts);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(unrelated.SelectMany(package => package.Files
            .Select(part => Path.Combine(fixture.Archive, package.SourceDirectory, part.RelativePath))));
        var current = await fixture.Publish("11", "1.2", "replacement", [old], publisher: publisher, binParts: 2);
        Assert.Equal(GogArchivePredecessor.From(old), Assert.Single(current.Replaces));
        Assert.All(current.Files, part => Assert.True(part.RecordedFileIdentity.HasMode));
        Assert.Equal(old.Files.Select(part => part.RelativePath), attempts);
        Assert.False(monitor.HasActivity());
        var recorded = await ReadGeneration(fixture, old);
        var evidence = Assert.IsType<GogArchiveModeObservation>(recorded.ModeObservation);
        Assert.Equal(current.GenerationId, evidence.ReplacementGeneration);
        Assert.True(evidence.ObservedUtc >= old.VerifiedUtc);
        Assert.Equal(old.Files.Take(2).Select(part => new GogArchiveObservedMode(part.RelativePath, part.FileIdentity.Mode)), evidence.Parts);
        var historical = JsonNode.Parse(before)!.AsObject();
        var renewed = JsonNode.Parse(File.ReadAllBytes(oldReceipt))!.AsObject();
        renewed.Remove("modeObservation");
        Assert.True(JsonNode.DeepEquals(historical, renewed));
        Assert.Null(GogArchiveManifestStore.LastModeObservationIssue(recorded));
        foreach (var (path, document) in foreignReceipts)
            Assert.Equal(document, File.ReadAllBytes(path));

        attempts.Clear();
        using var oldFiles = new GogArchiveManifestTests.OpenMonitor(old.Files.Select(part =>
            Path.Combine(fixture.Archive, old.SourceDirectory, part.RelativePath)));
        var repeated = await fixture.Publish("11", "1.2", "replacement", [old], publisher: publisher, binParts: 2);
        Assert.Equal(current.GenerationId, repeated.GenerationId);
        Assert.Empty(attempts);
        Assert.False(oldFiles.HasActivity());
        Assert.Equal(evidence.ObservedUtc, (await ReadGeneration(fixture, old)).ModeObservation!.ObservedUtc);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.Empty(preview.ManualRows);
        Assert.All(recorded.Files.Take(2), part => Assert.False(part.RecordedFileIdentity.HasMode));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UpdatingAnAdoptedReceiptDoesNotTouchRevocationsOrOtherApprovals(bool revoked, bool historicalApproval)
    {
        using var fixture = new Fixture();
        var old = await fixture.AdoptInPlace();
        fixture.Root.CreateFile("Archive/Other/setup_other.sh", "independent original");
        var saved = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings),
            new("44", "Other", "Other", InstallerSets: [new("Other", "setup_other.sh")]));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        var originalSets = await fixture.Store.ReadOriginalsAsync(fixture.Settings);
        var variant = new GogOriginalVariant(GogInstallPlatform.Linux, "en", "fixture-group");
        await fixture.Store.SaveOriginalsAsync(fixture.Settings, originalSets.Select(set =>
            new GogOriginalSelection(set, GogOriginalDecisionKind.Approved, variant)).ToArray());
        var decisionsPath = Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile);
        string? historicalFingerprint = null;
        if (revoked)
        {
            var approved = (await fixture.Store.ReadOriginalsAsync(fixture.Settings)).Single(set => set.Generation == old.GenerationId);
            await fixture.Store.SaveOriginalsAsync(fixture.Settings, [new(approved, GogOriginalDecisionKind.Revoked)]);
        }
        if (historicalApproval)
        {
            var original = originalSets.Single(set => set.Generation == old.GenerationId);
            var snapshot = await fixture.Store.LoadAsync(fixture.Settings);
            var document = JsonNode.Parse(File.ReadAllBytes(decisionsPath))!.AsObject();
            historicalFingerprint = GogOriginalDecisionCompatibilityTests.Fingerprint(fixture.Archive, snapshot, original);
            GogOriginalDecisionCompatibilityTests.MakeHistorical(document, original.Key.Installer.FileName, historicalFingerprint);
            GogOriginalDecisionCompatibilityTests.WriteDocument(decisionsPath, document);
        }
        var oldPath = WriteHistoricalModes(fixture, old, 2, old.Files[0].RelativePath);
        var decisions = File.ReadAllBytes(decisionsPath);
        var authority = Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalAuthorityFile);
        var authorityBefore = File.Exists(authority) ? File.ReadAllBytes(authority) : null;
        var oldRevision = (await fixture.Store.ReadOriginalsAsync(fixture.Settings)).Single(set => set.Generation == old.GenerationId);
        var current = await fixture.Publish("11", "2.0", "new installer", platform: GogInstallPlatform.Linux,
            installedRevision: old.PackageRevision);
        Assert.Equal(old.GenerationId, Assert.Single(current.Replaces).GenerationId);
        Assert.NotNull((await ReadGeneration(fixture, old)).ModeObservation);
        var updated = await fixture.Store.ReadOriginalsAsync(fixture.Settings);
        var unchanged = updated.Single(set => set.Generation == old.GenerationId);
        Assert.True(unchanged.Protected);
        Assert.False(unchanged.Approved);
        Assert.Equal(oldRevision.ApprovalStatus, unchanged.ApprovalStatus);
        Assert.Equal(oldRevision.Fingerprint, unchanged.Fingerprint);
        if (historicalFingerprint != null)
            Assert.Equal(historicalFingerprint, unchanged.Decision!.Fingerprint);
        Assert.True(updated.Single(set => set.Key.ProductId == "44").Approved);
        Assert.Equal(decisions, File.ReadAllBytes(decisionsPath));
        Assert.Equal(authorityBefore, File.Exists(authority) ? File.ReadAllBytes(authority) : null);
        Assert.False(JsonNode.Parse(File.ReadAllBytes(oldPath))!["files"]![0]!["fileIdentity"]!.AsObject().ContainsKey("mode"));
        using var api = new GogArchiveInventoryTests.Fixture(["11", "44"], ["11", "44"]);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), fixture.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        var row = model.SelectedInstallerSets.Single(set => set.Receipt?.GenerationId == old.GenerationId);
        Assert.NotEmpty(row.ReceiptModeDetails);
        Assert.NotEmpty(Assert.Single(row.Files).ObservedPermissions);
    }

    [Theory]
    [InlineData("content", nameof(GogArchiveModeObservationIssue.ContentMismatch), 2)]
    [InlineData("size", nameof(GogArchiveModeObservationIssue.MetadataChanged), 0)]
    [InlineData("missing", nameof(GogArchiveModeObservationIssue.MetadataChanged), 0)]
    [InlineData("mode", nameof(GogArchiveModeObservationIssue.MetadataChanged), 0)]
    [InlineData("folder", nameof(GogArchiveModeObservationIssue.MetadataChanged), 0)]
    public async Task APredecessorMismatchDoesNotChangeTheReceiptOrFailItsUpdate(string change, string problem, int hashCount)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "old package");
        var path = WriteHistoricalModes(fixture, old, 3, old.Files[0].RelativePath);
        var document = JsonNode.Parse(File.ReadAllBytes(path))!;
        var part = old.Files[1];
        var payloadPath = Path.Combine(fixture.Archive, old.SourceDirectory, part.RelativePath);
        switch (change)
        {
            case "content":
                // Pin valid metadata and a demonstrably incorrect digest without relying on timestamp races.
                var changed = old with { Files = old.Files.SetItem(1, part with { Sha256 = new string('A', 64) }) };
                var payload = new GogInstallerPayload(1, old.PackageRevision, changed.Files.Select(file =>
                    new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256)).ToArray());
                changed = changed with { PayloadRevision = payload.Revision, GenerationId = changed.ComputeGenerationId() };
                document["payloadRevision"] = changed.PayloadRevision;
                document["generationId"] = changed.GenerationId;
                document["files"]![1]!["sha256"] = changed.Files[1].Sha256;
                var newPath = ReceiptPath(fixture, changed);
                File.Move(path, newPath);
                path = newPath;
                old = changed;
                break;
            case "size": File.AppendAllText(payloadPath, "extra bytes"); break;
            case "missing": File.Delete(payloadPath); break;
            case "mode": document["files"]![1]!["fileIdentity"]!["mode"] = 0; break;
            case "folder": document["sourceIdentity"]!["inode"] = old.SourceIdentity!.Value.Inode + 1; break;
        }
        File.WriteAllText(path, document.ToJsonString());
        var before = File.ReadAllBytes(path);
        var attempts = new List<string>();
        var current = await fixture.Publish("11", "2", "superseding version", [old], publisher: ObserveHashes(attempts));
        Assert.Equal(old.GenerationId, Assert.Single(current.Replaces).GenerationId);
        Assert.Equal(hashCount, attempts.Count);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(problem, GogArchiveManifestStore.LastModeObservationIssue(await ReadGeneration(fixture, old)).ToString());
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeFileSync), 28, nameof(GogArchiveModeObservationIssue.ArchiveSpace), false)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeRename), 30, nameof(GogArchiveModeObservationIssue.GogArchiveReadOnly), false)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeDirectorySync), 5, nameof(GogArchiveModeObservationIssue.GogArchiveIoError), true)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeFileSync), 22, nameof(GogArchiveModeObservationIssue.GogArchiveDurabilityUnconfirmed), false)]
    public async Task OptionalReceiptWriteFailureLeavesTheUpdateUsableAndCanBeRetried(string boundary, int errno,
        string expectedIssue, bool afterRename)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "original");
        var path = WriteHistoricalModes(fixture, old, 2, old.Files[0].RelativePath);
        var before = File.ReadAllBytes(path);
        var faulted = false;
        var publisher = new GogArchiveManifestStore((step, name) =>
        {
            if (name != old.FileName || step.ToString() != boundary)
                return;
            faulted = true;
            var failure = new IOException("Isolated storage fault", errno);
            throw errno == 22 ? new GogArchiveDurabilityException(failure) : failure;
        });
        var receipt = await fixture.Publish("11", "2", "new package", [old], publisher: publisher);
        Assert.True(faulted);
        Assert.Equal(old.GenerationId, Assert.Single(receipt.Replaces).GenerationId);
        Assert.Equal(!afterRename, before.AsSpan().SequenceEqual(File.ReadAllBytes(path)));
        Assert.Equal(expectedIssue, GogArchiveManifestStore.LastModeObservationIssue(await ReadGeneration(fixture, old)).ToString());
        var attempts = new List<string>();
        var retried = await fixture.Publish("11", "2", "new package", [old], publisher: ObserveHashes(attempts));
        Assert.Equal(receipt.GenerationId, retried.GenerationId);
        Assert.Equal(afterRename ? 0 : old.Files.Length, attempts.Count);
        var updated = await ReadGeneration(fixture, old);
        Assert.NotNull(updated.ModeObservation);
        Assert.Null(GogArchiveManifestStore.LastModeObservationIssue(updated));
        Assert.False(updated.Files[0].RecordedFileIdentity.HasMode);
    }

    [Fact]
    public async Task FullOrAmbiguousReceiptsDoNotTriggerAnExtraPayloadRead()
    {
        using var fixture = new Fixture();
        var complete = await fixture.Publish("11", "1.0", "complete package");
        var historical = await fixture.Publish("11", "1.1", "older package");
        var path = WriteHistoricalModes(fixture, historical, 2, historical.Files[0].RelativePath);
        var before = File.ReadAllBytes(path);
        using var watch = new GogArchiveManifestTests.OpenMonitor(new[] { complete, historical }.SelectMany(package =>
            package.Files.Select(part => Path.Combine(fixture.Archive, package.SourceDirectory, part.RelativePath))));
        var attempts = new List<string>();
        var publisher = ObserveHashes(attempts);
        var archiveOnly = await fixture.Publish("11", "1.5", "first archive download of this version", publisher: publisher);
        await fixture.Publish("11", "1.6", "explicit update of complete receipt", [complete], publisher: publisher);
        var current = await fixture.Publish("11", "2.0", "ambiguous update", [historical, archiveOnly], publisher: publisher);
        Assert.Equal(2, current.Replaces.Length);
        Assert.Empty(attempts);
        Assert.False(watch.HasActivity());
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeFileSync), false)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeDirectorySync), true)]
    public async Task ProcessExitDuringOptionalModePublicationCanBeRetried(string boundary, bool afterRename)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "original", platform: GogInstallPlatform.Linux);
        var path = WriteHistoricalModes(fixture, old, 3, old.Files[0].RelativePath);
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(fixture.Settings));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
                     fixture.Root.RootPath, "mode-observation", boundary, old.PackageRevision, old.FileName })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        try { Assert.Equal("checkpoint", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10))); }
        finally
        {
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.NotEqual(0, child.ExitCode);
        Assert.Equal(afterRename, JsonNode.Parse(File.ReadAllBytes(path))!["modeObservation"] != null);

        var attempts = new List<string>();
        await fixture.Publish("11", "2", "replacement", platform: GogInstallPlatform.Linux,
            installedRevision: old.PackageRevision, publisher: ObserveHashes(attempts));
        var refreshed = await ReadGeneration(fixture, old);
        Assert.NotNull(refreshed.ModeObservation);
        Assert.False(refreshed.Files[0].RecordedFileIdentity.HasMode);
        Assert.Equal(afterRename ? 0 : 1, attempts.Count);
    }

    internal static async Task<int> RunModeObservationProbeAsync(string[] args, string root, DownloadSettings selection)
    {
        var store = new GogArchiveManifestStore((phase, name) =>
        {
            if (phase.ToString() == args[3] && name == args[5])
            {
                Console.WriteLine("checkpoint");
                Console.Out.Flush();
                Console.ReadLine();
            }
        });
        var stage = Path.Combine(root, "mode-probe-staging");
        Directory.CreateDirectory(stage);
        var bytes = Encoding.UTF8.GetBytes("replacement");
        var file = Path.Combine(stage, "setup.sh");
        File.WriteAllBytes(file, bytes);
        var package = new GogInstallerPackage("11", GogInstallPlatform.Linux, "Game 11", "2",
            [new("", "setup.sh", bytes.Length) { Checksum = new(bytes.Length, Convert.ToHexString(MD5.HashData(bytes))) }])
            { GroupId = "fixture-group", Language = "en" };
        var destination = await store.ResolveDestinationAsync(selection, GogArchiveVolume.Validate(selection),
            new("11", "Game 11", null), null, default);
        await store.PublishDownloadAsync(destination, package, new(stage, file, [file]), null, null, default,
            installedRevision: args[4]);
        return 0;
    }

    [Fact]
    public async Task PrivateMount_MediumSwitchDuringTheModeCheckLeavesThePublishedUpdateUsable()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: true);
        var old = await fixture.Publish("11", "1", "old package");
        var path = WriteHistoricalModes(fixture, old, 3, old.Files[0].RelativePath);
        var oldBytes = File.ReadAllBytes(path);
        var foreign = fixture.Root.CreateDirectory("DifferentDisk");
        fixture.Root.CreateFile("DifferentDisk/note.txt", "foreign files");
        var swapped = false;
        var tested = false;
        var publisher = new GogArchiveManifestStore((step, _) =>
        {
            if (step == GogArchiveManifestCheckpoint.PredecessorPartHashing && !swapped)
            {
                GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, fixture.Archive);
                swapped = tested = true;
                GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,ro", fixture.Archive);
            }
        });
        try
        {
            var current = await fixture.Publish("11", "2", "new package", [old], publisher: publisher, afterPublication: RestoreMount);
            Assert.True(tested);
            Assert.True(File.Exists(fixture.PartPath(current)));
            Assert.Equal(oldBytes, File.ReadAllBytes(path));
            Assert.Equal(GogArchiveModeObservationIssue.Unavailable,
                GogArchiveManifestStore.LastModeObservationIssue(await ReadGeneration(fixture, old)));
            Assert.Single(Directory.EnumerateFileSystemEntries(foreign));
            Assert.Equal("foreign files", File.ReadAllText(Path.Combine(foreign, "note.txt")));
        }
        finally { RestoreMount(); }
        await fixture.Publish("11", "2", "new package", [old]);
        Assert.NotNull((await ReadGeneration(fixture, old)).ModeObservation);

        void RestoreMount()
        {
            if (!swapped)
                return;
            GogArchiveManifestTests.MountCommand("umount", fixture.Archive);
            swapped = false;
        }
    }

    [Fact]
    public async Task MissingSha256IsRejectedWithoutOpeningHistoricalInstallers()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "old package");
        var path = WriteHistoricalModes(fixture, old, 2, old.Files[0].RelativePath);
        var document = JsonNode.Parse(File.ReadAllBytes(path))!;
        document["files"]![1]!.AsObject().Remove("sha256");
        File.WriteAllText(path, document.ToJsonString());
        var before = File.ReadAllBytes(path);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(old.Files.Select(part =>
            Path.Combine(fixture.Archive, old.SourceDirectory, part.RelativePath)));
        var attempts = new List<string>();
        await Assert.ThrowsAsync<IOException>(() =>
            fixture.Publish("11", "2", "new package", [old], publisher: ObserveHashes(attempts)));
        Assert.Empty(attempts);
        Assert.False(monitor.HasActivity());
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task ACombinedDlcUpdateOnlyObservesItsOwnPredecessorInTheSharedFolder()
    {
        using var fixture = new Fixture();
        var game = await fixture.Publish("11", "1.0", "base game");
        var dlc = await fixture.Publish("22", "1.0", "previous DLC", parent: "11");
        Assert.Equal(game.Assignment.RelativePath, dlc.Assignment.RelativePath);
        var gameReceipt = WriteHistoricalModes(fixture, game, 3, game.Files[0].RelativePath);
        WriteHistoricalModes(fixture, dlc, 3, dlc.Files[0].RelativePath);
        var baseReceipt = File.ReadAllBytes(gameReceipt);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(game.Files.Select(part =>
            Path.Combine(fixture.Archive, game.SourceDirectory, part.RelativePath)));
        var attempts = new List<string>();
        var installation = Guid.NewGuid();
        var current = await fixture.Publish("22", "2.0", "updated DLC", [dlc], parent: "11",
            combinedInstallation: installation, publisher: ObserveHashes(attempts));
        Assert.Equal(installation, current.InstallCleanup?.Operation);
        Assert.Equal(dlc.GenerationId, Assert.Single(current.Replaces).GenerationId);
        Assert.Equal(dlc.Files.Select(part => part.RelativePath), attempts);
        Assert.NotNull((await ReadGeneration(fixture, dlc)).ModeObservation);
        Assert.False(monitor.HasActivity());
        Assert.Equal(baseReceipt, File.ReadAllBytes(gameReceipt));
    }

    private static GogArchiveManifestStore ObserveHashes(List<string> paths) => new((step, name) =>
    {
        if (step == GogArchiveManifestCheckpoint.PredecessorPartHashing)
            paths.Add(name);
    });

    private static async Task<GogArchivePackageReceipt> ReadGeneration(Fixture fixture, GogArchivePackageReceipt receipt) =>
        Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts, package => package.GenerationId == receipt.GenerationId);

    private static string WriteHistoricalModes(Fixture fixture, GogArchivePackageReceipt receipt, int schema, params string[] missingModes)
    {
        var path = ReceiptPath(fixture, receipt);
        var document = JsonNode.Parse(File.ReadAllBytes(path))!;
        if (receipt.Layout == GogArchivePublicationLayout.Unspecified)
            document["schemaVersion"] = schema;
        foreach (var part in document["files"]!.AsArray())
            if (missingModes.Contains(part!["relativePath"]!.GetValue<string>()))
                part["fileIdentity"]!.AsObject().Remove("mode");
        File.WriteAllText(path, document.ToJsonString());
        return path;
    }
}
