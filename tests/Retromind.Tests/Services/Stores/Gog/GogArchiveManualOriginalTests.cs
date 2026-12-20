using System.Collections.Immutable;
using System.Security.Cryptography;
using Retromind.Models;
using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task ManualOriginalWithMissingBinNumberStaysProtected()
    {
        using var fixture = new Fixture();
        var (original, part, replacement, _) = await PrepareManualOriginal(fixture, "setup_original_1.0", "2");
        var settings = fixture.Settings.ProtectExistingInstallers();
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        Assert.Empty(preview.ManualRows);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(part));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task ManualOriginalJournalsFirstRemovalAndResumesTheSameSet()
    {
        using var fixture = new Fixture();
        var (original, part, replacement, reference) = await PrepareManualOriginal(fixture, "setup_original_1.0");
        var settings = fixture.Settings.ProtectExistingInstallers();
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var candidate = Assert.Single(preview.ManualRows);
        preview = await SeedHistoricalReviewAsync(fixture, settings, preview, candidate);
        candidate = Assert.Single(preview.ManualRows);
        var originalBytes = File.ReadAllBytes(original);
        using var interrupted = new CancellationTokenSource();
        var store = new GogArchiveManifestStore((phase, path) =>
        {
            if (phase == GogArchiveManifestCheckpoint.CleanupResultSaved && path.EndsWith("-1.bin", StringComparison.Ordinal))
                interrupted.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.RemoveReviewedInstallerAsync(settings, preview, candidate, () => true, interrupted.Token));
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(original));
        var reopened = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var workspace = Assert.Single(reopened.Originals).Progress!.Workspace!;
        Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(fixture.Archive, workspace.Progress.Folder, reference.FileName)));
        var remaining = Assert.Single(reopened.ManualRows);
        var savedSet = Assert.Single(reopened.OriginalSets);
        Assert.False(savedSet.Approved);
        Assert.True(savedSet.Protected);
        Assert.Null(HistoricalScope(fixture.Settings, Guid.NewGuid(), ["11"]));
        Assert.Equal(reference.FileName, Assert.Single(remaining.Files).Name);
        Assert.Equal(replacement.GenerationId, remaining.Replacement.GenerationId);
        Assert.Contains(reopened.Originals, row => row.Key?.Installer == reference &&
            row.Progress?.Steps.Any(step => step.OriginalFile == Path.GetFileName(part) && step.State == GogArchiveCleanupStepState.Removed) == true);
        Assert.Equal(GogArchiveCleanupRun.Finished, (await fixture.Store.RemoveReviewedInstallerAsync(settings, reopened, remaining,
            () => true, default)).Status);
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        Assert.DoesNotContain(reference, Assert.Single((await fixture.Store.LoadAsync(settings)).Assignments).BoundInstallers);
    }

    [Fact]
    public async Task ReviewedOriginalPreparedWorkspaceSurvivesProcessExitAndNeedsAnotherExplicitDecision()
    {
        using var fixture = new Fixture();
        var (original, part, replacement, reference) = await PrepareManualOriginal(fixture, "setup_original_unknown");
        var settings = fixture.Settings.ProtectExistingInstallers();
        var originals = new[] { original, part }.ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes);
        var originalPreview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        await SeedHistoricalReviewAsync(fixture, settings, originalPreview, Assert.Single(originalPreview.ManualRows));
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
        var process = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = fixture.Root.RootPath
        };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            fixture.Root.RootPath, nameof(GogArchiveManifestCheckpoint.RemovalPrepared), "reviewed" })
            process.ArgumentList.Add(argument);
        using (var child = Process.Start(process)!)
        {
            try { Assert.Equal("checkpoint", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15))); }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.NotEqual(0, child.ExitCode);
        }
        var reopened = new GogArchiveManifestStore();
        await reopened.RunCleanupAsync(fixture.Settings, [], () => true);
        var preview = await reopened.PreviewReviewedCleanupAsync(settings, default);
        var pending = Assert.Single(preview.Originals).Progress!;
        var workspace = pending.Workspace!;
        Assert.All(originals, file => Assert.Equal(file.Value, File.ReadAllBytes(Path.Combine(fixture.Archive, workspace.Progress.Folder, file.Key))));
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(part));
        var candidate = Assert.Single(preview.ManualRows);
        Assert.Equal(2, candidate.Files.Count);
        Assert.Equal(GogArchiveCleanupRun.Finished, (await reopened.RemoveReviewedInstallerAsync(settings, preview, candidate,
            () => true, default)).Status);
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        Assert.Contains(new GogOriginalKey("11", reference), (await reopened.PreviewReviewedCleanupAsync(settings, default)).RemovedOriginals);
        Assert.False(Directory.Exists(Path.Combine(fixture.Archive, workspace.Progress.Folder)));
    }

    [Theory]
    [InlineData("unknown", "unknown")]
    [InlineData("2.0", "2.0")]
    public async Task ReviewedOriginalUsesContentAndExplicitBindingWithoutAutomaticApproval(string localVersion, string offered)
    {
        using var fixture = new Fixture();
        var (original, part, replacement, reference) = await PrepareManualOriginal(fixture, "setup_original_" + localVersion, version: offered);
        var settings = fixture.Settings.ProtectExistingInstallers();
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var row = Assert.Single(preview.ManualRows);
        var receiptBefore = File.ReadAllBytes(ReceiptPath(fixture, replacement));
        Assert.Equal(GogArchiveCleanupRun.Protected, (await fixture.Store.RemoveReviewedInstallerAsync(settings, preview, row,
            () => true, default)).Status);
        Assert.Equal(receiptBefore, File.ReadAllBytes(ReceiptPath(fixture, replacement)));
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(part));
        preview = await SeedHistoricalReviewAsync(fixture, settings, preview, row);
        row = Assert.Single(preview.ManualRows);
        Assert.False(File.Exists(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile)));

        var checkedParts = new List<string>();
        var store = new GogArchiveManifestStore((phase, path) =>
        {
            if (phase == GogArchiveManifestCheckpoint.CleanupFileChecked)
                checkedParts.Add(path);
        });
        Assert.Equal(GogArchiveCleanupRun.Finished, (await store.RemoveReviewedInstallerAsync(settings, preview, row,
            () => true, default)).Status);
        Assert.Equal(4, checkedParts.Count);
        Assert.Equal(4, checkedParts.Distinct().Count());
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(part));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        Assert.False(File.Exists(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile)));
        var after = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        Assert.Contains(new GogOriginalKey("11", reference), after.RemovedOriginals);
        Assert.Equal("Cleaned", Assert.Single(after.Originals).State);
        Assert.DoesNotContain(reference, Assert.Single(after.Overview.Manifest.Assignments).BoundInstallers);

        // A later file at the same path still exists and is not included in the old history's hidden set.
        await File.WriteAllTextAsync(original, "new user file");
        var reopened = await store.RefreshReviewedCleanupAsync(settings, default);
        Assert.DoesNotContain(new GogOriginalKey("11", reference), reopened.RemovedOriginals);
        Assert.Equal("new user file", await File.ReadAllTextAsync(original));
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupUnlinked))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeRename))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeRename), true)]
    public async Task ReviewedOriginalProcessExitKeepsTheJournalAndOnlyFinalizesKnownRemovals(string boundary, bool originalReplaced = false)
    {
        using var fixture = new Fixture();
        var (original, part, replacement, reference) = await PrepareManualOriginal(fixture, "setup_original_unknown");
        var originalBytes = File.ReadAllBytes(original);
        var settings = fixture.Settings.ProtectExistingInstallers();
        var root = fixture.Root.RootPath;
        var originalPreview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        await SeedHistoricalReviewAsync(fixture, settings, originalPreview, Assert.Single(originalPreview.ManualRows));
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = root
        };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe", root, boundary, "reviewed" })
            info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        try
        {
            Assert.Equal("checkpoint", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.NotEqual(0, child.ExitCode);
        Assert.False(File.Exists(part));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        var before = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        Assert.Contains(reference, Assert.Single(before.Overview.Manifest.Assignments).BoundInstallers);
        if (boundary == nameof(GogArchiveManifestCheckpoint.CleanupUnlinked))
        {
            var stopped = Assert.Single(before.Originals);
            Assert.Equal("Cleanup.Step.Uncertain", stopped.Reason);
            Assert.Equal(GogArchiveCleanupStepState.Pending, Assert.Single(stopped.Progress!.Steps).State);
            Assert.Empty(before.ManualRows);
            Assert.False(File.Exists(original));
            Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(fixture.Archive,
                stopped.Progress.Workspace!.Progress.Folder, reference.FileName)));
            var recorded = await fixture.Store.RefreshReviewedCleanupAsync(settings, default);
            Assert.Equal(originalBytes, File.ReadAllBytes(original));
            Assert.Equal(GogArchiveCleanupStepState.Uncertain, Assert.Single(Assert.Single(recorded.Originals).Progress!.Steps).State);
            Assert.Contains(reference, Assert.Single((await fixture.Store.LoadAsync(settings)).Assignments).BoundInstallers);
            return;
        }

        Assert.False(File.Exists(original));
        Assert.All(Assert.Single(before.Originals).Progress!.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
        if (originalReplaced)
            await File.WriteAllTextAsync(original, "new file at the original path");
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(false), fixture.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        if (originalReplaced)
        {
            Assert.Equal("new file at the original path", await File.ReadAllTextAsync(original));
            Assert.Contains(reference, Assert.Single((await fixture.Store.LoadAsync(settings)).Assignments).BoundInstallers);
            Assert.Contains(model.SelectedInstallerSets, row => row.Name == reference.FileName);
            Assert.Empty((await fixture.Store.PreviewReviewedCleanupAsync(settings, default)).ManualRows);
            return;
        }
        Assert.Equal(replacement.GenerationId, Assert.Single(model.SelectedInstallerSets).Receipt?.GenerationId);
        Assert.Contains(reference, Assert.Single((await fixture.Store.LoadAsync(settings)).Assignments).BoundInstallers);
        await model.ReviewGogCleanup.ExecuteAsync(null);
        Assert.DoesNotContain(reference, Assert.Single((await fixture.Store.LoadAsync(settings)).Assignments).BoundInstallers);
        Assert.Equal("Cleaned", Assert.Single((await fixture.Store.PreviewReviewedCleanupAsync(settings, default)).Originals).State);
    }

    [Theory]
    [InlineData("added part")]
    [InlineData("bound part")]
    [InlineData("ignored part")]
    [InlineData("damaged replacement")]
    public async Task ManualOriginalProtectsChangedOrConflictingSetsAndInvalidReplacements(string scenario)
    {
        using var fixture = new Fixture();
        var (original, part, replacement, reference) = await PrepareManualOriginal(fixture, "setup_original_unknown");
        var settings = fixture.Settings.ProtectExistingInstallers();
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var row = Assert.Single(preview.ManualRows);
        preview = await SeedHistoricalReviewAsync(fixture, settings, preview, row);
        row = Assert.Single(preview.ManualRows);
        string? extra = null;
        switch (scenario)
        {
            case "added part":
                extra = fixture.Root.CreateFile("Archive/Original/setup_original_unknown-2.bin", "new part");
                break;
            case "bound part":
                Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await fixture.Store.SaveAsync(settings, preview.Overview.Manifest,
                    new("22", "DLC", reference.Directory, "11", [new(reference.Directory, Path.GetFileName(part))]))).Status);
                break;
            case "ignored part":
                var manifest = preview.Overview.Manifest.Document! with
                {
                    IgnoredImports = [new(reference.Directory, [Path.GetFileName(part)])]
                };
                await WriteMetadata(Path.Combine(fixture.Archive, GogArchiveManifest.FileName), manifest);
                break;
            case "damaged replacement":
                var path = fixture.PartPath(replacement);
                await File.WriteAllTextAsync(path, new string('x', "provider replacement".Length));
                using (var dir = new LinuxFileSystemHelper.DirectoryHandle(Path.GetDirectoryName(path)!,
                           LinuxFileSystemHelper.ReadEntryIdentity(Path.GetDirectoryName(path)!)!.Value))
                    await WriteMetadata(Path.Combine(fixture.Archive, reference.Directory, replacement.FileName),
                        row.Replacement with { Files = replacement.Files.SetItem(0, replacement.Files[0] with
                            { FileIdentity = dir.ObserveFile(Path.GetFileName(path))!.Value }) });
                preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
                row = Assert.Single(preview.ManualRows);
                break;
        }

        var result = await fixture.Store.RemoveReviewedInstallerAsync(settings, preview, row, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Protected, result.Status);
        Assert.Empty(result.Removed);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(part));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        Assert.Contains(reference, (await fixture.Store.LoadAsync(settings)).Assignments.Single(assignment => assignment.ProductId == "11").BoundInstallers);
        if (extra != null) Assert.True(File.Exists(extra));
        if (scenario is "bound part" or "ignored part")
            Assert.Empty((await fixture.Store.PreviewReviewedCleanupAsync(settings, default)).ManualRows);

        static Task WriteMetadata<T>(string path, T value) => File.WriteAllTextAsync(path,
            JsonSerializer.Serialize(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    [Fact]
    public async Task PrivateMount_ReviewedOriginalOnlyResumesOnTheSameConfirmedArchive()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: true);
        var (original, part, replacement, _) = await PrepareManualOriginal(fixture, "setup_original_unknown");
        var originalBytes = File.ReadAllBytes(original);
        var settings = fixture.Settings;
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var candidate = Assert.Single(preview.ManualRows);
        preview = await SeedHistoricalReviewAsync(fixture, settings, preview, candidate);
        candidate = Assert.Single(preview.ManualRows);
        using var cancelled = new CancellationTokenSource();
        var store = new GogArchiveManifestStore((checkpoint, path) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.CleanupResultSaved && path.EndsWith("-1.bin", StringComparison.Ordinal))
                cancelled.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.RemoveReviewedInstallerAsync(settings, preview, candidate, () => true, cancelled.Token));
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(part));
        var paused = await store.PreviewReviewedCleanupAsync(settings, default);
        var workspace = Assert.Single(paused.Originals).Progress!.Workspace!;
        Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(fixture.Archive, workspace.Progress.Folder, Path.GetFileName(original))));
        fixture.Unmount(lazy: true);
        var other = fixture.Root.CreateDirectory("Different archive");
        var foreign = fixture.Root.CreateFile("Different archive/keep.txt", "foreign file");
        File.Copy(fixture.Root.GetPath("Disk", GogArchiveVolume.MarkerName), Path.Combine(other, GogArchiveVolume.MarkerName));
        GogArchiveManifestTests.MountCommand("mount", "--bind", other, fixture.Archive);
        try
        {
            Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, (await store.RemoveReviewedInstallerAsync(settings,
                preview, candidate, () => true, default)).Status);
            Assert.Equal("foreign file", await File.ReadAllTextAsync(foreign));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", fixture.Archive); }

        fixture.Remount();
        preview = await store.PreviewReviewedCleanupAsync(settings, default);
        var resumed = Assert.Single(preview.ManualRows);
        Assert.Equal(replacement.GenerationId, resumed.Replacement.GenerationId);
        Assert.Equal(Path.GetFileName(original), Assert.Single(resumed.Files).Name);
        Assert.Equal(GogArchiveCleanupRun.Finished, (await store.RemoveReviewedInstallerAsync(settings, preview, resumed,
            () => true, default)).Status);
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeneathASteelSkyIdenticalCopyRequiresManualRemovalAndSeparateFiles(bool hardlink)
    {
        using var fixture = new Fixture();
        const string product = "1207658695";
        const string folder = "Beneath a Steel Sky";
        const string file = "beneath_a_steel_sky_en_gog_2_20150.sh";
        const string payload = "same complete installer";
        var old = fixture.Root.CreateFile($"Archive/{folder}/{file}", payload);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await fixture.Store.SaveAsync(fixture.Settings,
            await fixture.Store.LoadAsync(fixture.Settings), new(product, folder + " (1994)", folder,
                InstallerSets: [new(folder, file)]))).Status);
        var set = Assert.Single(await fixture.Store.ReadOriginalsAsync(fixture.Settings));
        await fixture.Store.SeedHistoricalOriginalsAsync(fixture.Settings, [new(set, GogOriginalDecisionKind.Approved, set.ApprovalVariant)]);
        var scope = HistoricalScope(fixture.Settings, Guid.NewGuid(), [product]);
        Assert.NotNull(scope);
        var replacement = await fixture.Publish(product, "gog-2", payload, platform: GogInstallPlatform.Linux,
            group: "installer_linux_en", installerFileName: file, historicalReceipt: true);
        Assert.Null(replacement.OriginalPublication);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(old));
        var archived = fixture.PartPath(replacement);
        if (hardlink)
        {
            File.Delete(old);
            var link = new ProcessStartInfo("ln") { UseShellExecute = false };
            link.ArgumentList.Add(archived);
            link.ArgumentList.Add(old);
            using var process = Process.Start(link)!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        var settings = fixture.Settings.ProtectExistingInstallers();
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        if (hardlink)
        {
            Assert.Empty(preview.ManualRows);
            Assert.True(File.Exists(old));
            Assert.Equal(payload, await File.ReadAllTextAsync(archived));
            return;
        }

        var row = Assert.Single(preview.ManualRows);
        preview = await SeedHistoricalReviewAsync(fixture, settings, preview, row);
        row = Assert.Single(preview.ManualRows);
        Assert.Equal(replacement.GenerationId, row.Replacement.GenerationId);
        Assert.Equal(set.Key.Installer, row.Installer);
        Assert.Equal(GogArchiveCleanupRun.Finished, (await fixture.Store.RemoveReviewedInstallerAsync(settings, preview, row,
            () => true, default)).Status);
        Assert.False(File.Exists(old));
        Assert.Equal(payload, await File.ReadAllTextAsync(archived));
        var after = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        Assert.Equal("Cleaned", Assert.Single(after.Originals).State);
        Assert.DoesNotContain(set.Key.Installer, Assert.Single(after.Overview.Manifest.Assignments).BoundInstallers);
    }

    // Model the durable review published by an older application before it created
    // its physical workspace. The current executor may only resume this saved review.
    private static async Task<GogArchiveCleanupPreview> SeedHistoricalReviewAsync(Fixture fixture, DownloadSettings settings,
        GogArchiveCleanupPreview preview, GogArchiveManualCleanupRow candidate)
    {
        var set = Assert.Single(preview.OriginalSets, set => set.Key == new GogOriginalKey(candidate.Assignment.ProductId, candidate.Installer));
        var operation = Guid.NewGuid();
        var link = set.Approved
            ? new GogOriginalReplacement(set.Decision!.Revision, set.Key.Installer, set.Generation,
                candidate.Previous?.Files.Length ?? set.Decision.LocalParts.Length)
            : new GogOriginalReplacement(operation, set.Key.Installer, null, set.Parts.Length, Reviewed:
                new(set.Fingerprint, preview.Overview.ManifestStamp!.Value, set.Decision?.Revision,
                    set.Parts.Select(part => part with { Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(
                        Path.Combine(fixture.Archive, set.Key.Installer.Directory, part.Name)))) }).ToImmutableArray()));
        var review = new GogOriginalPublication(operation, GogOriginalCompletion.ReviewedRemoval, [link], PreparedConsent: operation);
        var prior = candidate.Replacement.PreparedPublications.IsDefault ? [] : candidate.Replacement.PreparedPublications;
        EditReceipt(fixture, candidate.Replacement, json => json["preparedPublications"] =
            JsonSerializer.SerializeToNode(prior.Add(review), JsonOptionsForAbandonment));
        return await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
    }

    private static async Task<(string Original, string Part, GogArchivePackageReceipt Replacement,
        GogArchiveInstallerReference Reference)> PrepareManualOriginal(Fixture fixture, string stem, string partNumber = "1",
        string version = "2.0")
    {
        const string folder = "Original";
        var file = fixture.Root.CreateFile($"Archive/{folder}/{stem}.exe", "local original installer");
        var part = fixture.Root.CreateFile($"Archive/{folder}/{stem}-{partNumber}.bin", "local original data");
        var reference = new GogArchiveInstallerReference(folder, Path.GetFileName(file));
        var written = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings),
            new("11", folder, folder, InstallerSets: [reference]));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, written.Status);
        var replacement = await fixture.Publish("11", version, "provider replacement",
            installerFileName: "setup_original_2.0.exe");
        return (file, part, replacement, reference);
    }
}
