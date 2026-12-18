using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedRemovalReadsEachPartExactlyOnce(bool adopted)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = adopted ? await PublishAdoptedPair(fixture, multipart: true) : await PublishPair(fixture);
        var sidecar = fixture.Root.CreateFile("Archive/" + old.SourceDirectory + "/keep.txt", "foreign file");
        var paths = PartPaths(fixture, old).Concat(PartPaths(fixture, replacement)).ToArray();
        using var reads = new GogArchiveManifestTests.OpenMonitor(paths);
        var (preview, metadata) = await PreparePair(fixture, old);
        using var review = metadata;
        var total = old.Files.Sum(part => part.Size) + replacement.Files.Sum(part => part.Size);
        Assert.Equal(total, review.VerificationBytes);
        Assert.False(reads.HasActivity());
        Assert.Null(review.LegacyMountPin);
        var progress = new CleanupByteProgress();
        var result = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, review, () => true, default, progress);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Equal(total, result.CheckedBytes);
        Assert.Equal(total, progress.Values.Last());
        Assert.Equal(result.Removed.Count, old.Files.Length);
        var opens = reads.CountOpens();
        Assert.All(opens, count => Assert.Equal(1, count.Value));
        output.WriteLine($"Read {result.CheckedBytes} installer bytes for {opens.Count} files ({string.Join(", ", opens.Values)} opens).");
        Assert.Equal("foreign file", File.ReadAllText(sidecar));
        Assert.All(PartPaths(fixture, replacement), path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationHoldsNoArchiveLeaseAndWontUseChangedFiles(bool changeDuringDialog)
    {
        using var fixture = new Fixture(enableCleanup: false);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (old, replacement) = await PublishPair(fixture);
        var paths = PartPaths(fixture, old).Concat(PartPaths(fixture, replacement)).ToArray();
        var originalReceipt = File.ReadAllBytes(ReceiptPath(fixture, old));
        using var reads = new GogArchiveManifestTests.OpenMonitor(paths);
        var prompted = false;
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings, () => Task.FromResult<string?>(null),
            message =>
            {
                prompted = true;
                Assert.False(reads.HasActivity());
                Assert.All(PartPaths(fixture, old), path => Assert.Contains(Path.GetFileName(path), message));
                using var archive = new LinuxFileSystemHelper.DirectoryHandle(fixture.Archive,
                    LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value);
                var name = GogArchiveManifest.LeaseName;
                using var lease = archive.OpenRegularFile(name, FileMode.Open, FileAccess.Read, archive.ReadRegularFile(name), out _);
                Assert.True(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease));
                if (changeDuringDialog)
                    File.AppendAllText(paths[0], "changed during confirmation");
                return Task.FromResult(changeDuringDialog);
            }, fixture.Store, removalQueue: queue.Manager);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Receipt?.GenerationId == old.GenerationId);
        await model.RemovalReady;
        Assert.True(model.RemoveReviewedInstaller.CanExecute(null));
        Assert.False(reads.HasActivity());
        await model.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.True(prompted);
        var opens = reads.CountOpens();
        Assert.Equal(changeDuringDialog ? 1 : 0, opens[paths[0]]); // The only permitted open is the test's own write.
        Assert.All(opens.Where(file => file.Key != paths[0]), count => Assert.Equal(0, count.Value));
        Assert.Equal(originalReceipt, File.ReadAllBytes(ReceiptPath(fixture, old)));
        Assert.All(paths, path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("changed-while-reading")]
    [InlineData("cancelled")]
    [InlineData("revoked")]
    [InlineData("journal-sync")]
    public async Task SinglePassRemovalKeepsBothSetsWhenVerificationOrIntentFails(string scenario)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishAdoptedPair(fixture, multipart: true);
        var oldPath = fixture.PartPath(old);
        var target = fixture.PartPath(replacement);
        if (scenario == "corrupt")
        {
            File.WriteAllBytes(target, Enumerable.Repeat((byte)'X', (int)new FileInfo(target).Length).ToArray());
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(Path.GetDirectoryName(target)!, replacement.SourceIdentity!.Value);
            var actual = directory.ObserveFile(Path.GetFileName(target))!.Value;
            EditReceipt(fixture, replacement, json =>
            {
                var stamp = JsonSerializer.SerializeToNode(actual, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
                stamp.Remove("mode");
                json["files"]![0]!["fileIdentity"] = stamp;
            });
        }

        var (preview, metadata) = await PreparePair(fixture, old);
        using var review = metadata;
        var originalReceipt = File.ReadAllBytes(ReceiptPath(fixture, old));
        if (scenario == "missing")
            File.Move(target, fixture.Root.GetPath("retained-target"));
        if (scenario == "revoked")
        {
            var original = Assert.Single(await fixture.Store.ReadOriginalsAsync(fixture.Settings), set => set.Generation == old.GenerationId);
            await fixture.Store.SaveOriginalsAsync(fixture.Settings, [new(original, GogOriginalDecisionKind.Revoked)]);
        }
        using var cancel = new CancellationTokenSource();
        using var reads = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, old));
        var fault = new CleanupIntentFault(ReceiptPath(fixture, old), () => scenario == "journal-sync", interrupt: false);
        var store = new GogArchiveManifestStore((step, name) =>
        {
            fault.Checkpoint(step, name);
            if (step != GogArchiveManifestCheckpoint.CleanupFileChecked ||
                name != FromArchiveRoot(fixture, oldPath))
                return;
            if (scenario == "cancelled") cancel.Cancel();
            if (scenario == "changed-while-reading") File.AppendAllText(target, "replaced during verification");
        });
        var result = await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, review, () => true, cancel.Token);
        Assert.NotEqual(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Empty(result.Removed);
        Assert.Equal(scenario == "cancelled", result.Cancelled);
        if (scenario is "missing" or "revoked")
            Assert.Equal(0, result.CheckedBytes);
        if (scenario == "journal-sync")
        {
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, result.Status);
            Assert.Equal(1, fault.Failures);
        }
        else
            Assert.Equal(originalReceipt, File.ReadAllBytes(ReceiptPath(fixture, old)));
        Assert.All(PartPaths(fixture, old), path => Assert.True(File.Exists(path)));
        Assert.True(File.Exists(scenario == "missing" ? fixture.Root.GetPath("retained-target") : target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateMount_SinglePassRemovalRejectsRemountBeforeOrDuringVerification(bool duringRead)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, replacement) = await PublishPair(fixture);
        var (preview, metadata) = await PreparePair(fixture, old);
        using var review = metadata;
        var keep = File.ReadAllBytes(ReceiptPath(fixture, old));
        var remounted = false;
        void Remount()
        {
            fixture.Unmount(lazy: true);
            fixture.Remount();
            remounted = true;
        }
        if (!duringRead) Remount();
        var store = new GogArchiveManifestStore((step, _) =>
        {
            if (duringRead && !remounted && step == GogArchiveManifestCheckpoint.CleanupFileChecked)
                Remount();
        });
        var result = await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, review, () => true, default);
        Assert.True(remounted);
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, result.Status);
        Assert.Equal(duringRead, result.CheckedBytes > 0);
        Assert.Empty(result.Removed);
        Assert.Equal(keep, File.ReadAllBytes(ReceiptPath(fixture, old)));
        Assert.All(PartPaths(fixture, old).Concat(PartPaths(fixture, replacement)), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task PrivateMount_OlderKernelWatchDetectsRemountWithoutPinningTheArchive()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, _) = await PublishPair(fixture);
        var (preview, metadata) = await PreparePair(fixture, old);
        using var review = metadata;
        using var watch = Assert.IsType<LinuxFileSystemHelper.MountChangeWatch>(LinuxFileSystemHelper.MountChangeWatch.Open());
        using var legacy = review with { UniqueMount = null, MountWatch = watch };
        Assert.Null(legacy.LegacyMountPin);
        Assert.True(watch.IsCurrent());
        fixture.Unmount();
        fixture.Remount();
        var result = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, legacy, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, result.Status);
        Assert.Equal(0, result.CheckedBytes);
        Assert.False(watch.IsCurrent());
        Assert.All(PartPaths(fixture, old), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task AnInsufficientDescriptorBudgetStopsBeforeAnyRemovalIntent()
    {
        using var fixture = new Fixture(enableCleanup: false);
        var old = await fixture.Publish("11", "1.0", "previous", binParts: 30);
        var replacement = await fixture.Publish("11", "2.0", "replacement", [old], binParts: 30);
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(fixture.Settings));
        var before = File.ReadAllBytes(ReceiptPath(fixture, old));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardError = true, WorkingDirectory = fixture.Root.RootPath
        };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location,
            "--gog-archive-cleanup-probe", fixture.Root.RootPath, "single-pass-fd-limit" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(process.ExitCode == 0, await errors);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.All(PartPaths(fixture, old).Concat(PartPaths(fixture, replacement)), path => Assert.True(File.Exists(path)));
        Assert.Equal(before, File.ReadAllBytes(ReceiptPath(fixture, old)));
    }

    private static async Task<int> RunSinglePassFdLimitProbeAsync(DownloadSettings selection)
    {
        var store = new GogArchiveManifestStore();
        var preview = await store.PreviewReviewedCleanupAsync(selection, default);
        var row = Assert.Single(preview.Rows, candidate => candidate.RemovalReplacement != null);
        var prepared = await store.PrepareCleanupAsync(selection, preview, row, default);
        using var review = Assert.IsType<GogArchiveManualCleanupProof>(prepared.ManualProof);
        const int noFile = 7; // RLIMIT_NOFILE
        Assert.Equal(0, GetResourceLimit(noFile, out var saved));
        var budget = (nuint)(Directory.GetFileSystemEntries("/proc/self/fd").Length + 16);
        Assert.Equal(0, SetResourceLimit(noFile, new DescriptorLimit { Current = budget, Maximum = saved.Maximum }));
        GogArchiveManualCleanupResult result;
        try { result = await store.RemoveCheckedGenerationAsync(selection, preview, review, () => true, default); }
        finally { Assert.Equal(0, SetResourceLimit(noFile, saved)); }
        Assert.NotEqual(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Empty(result.Removed);
        Assert.InRange(result.CheckedBytes, 1, review.VerificationBytes - 1);
        return 0;
    }

    private static async Task<(GogArchiveCleanupPreview Preview, GogArchiveManualCleanupProof Review)> PreparePair(
        Fixture fixture, GogArchivePackageReceipt old)
    {
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var prepared = await fixture.Store.PrepareCleanupAsync(fixture.Settings, preview, Find(preview, old), default);
        Assert.Equal(GogArchiveCleanupStatus.Pending, prepared.Status);
        Assert.Equal(0, prepared.CheckedBytes);
        return (preview, Assert.IsType<GogArchiveManualCleanupProof>(prepared.ManualProof));
    }

    private static string FromArchiveRoot(Fixture fixture, string path) => Path.GetRelativePath(fixture.Archive, path);

    private sealed class CleanupByteProgress : IProgress<long>
    {
        internal List<long> Values { get; } = [];
        public void Report(long value) => Values.Add(value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DescriptorLimit
    {
        internal nuint Current;
        internal nuint Maximum;
    }

    [DllImport("libc", EntryPoint = "getrlimit")]
    private static extern int GetResourceLimit(int resource, out DescriptorLimit limit);

    [DllImport("libc", EntryPoint = "setrlimit")]
    private static extern int SetResourceLimit(int resource, in DescriptorLimit limit);
}
