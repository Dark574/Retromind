using System.Diagnostics;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("automatic-original", false)]
    [InlineData("reviewed-original", false)]
    [InlineData("automatic-generation", false)]
    [InlineData("reviewed-generation", false)]
    [InlineData("automatic-original", true)]
    [InlineData("reviewed-original", true)]
    [InlineData("automatic-generation", true)]
    [InlineData("reviewed-generation", true)]
    public async Task ReusedCleanupIntentMustBeDurablyPublishedBeforeUnlink(string route, bool restart)
    {
        using var fixture = new Fixture();
        var reviewed = route.StartsWith("reviewed-", StringComparison.Ordinal);
        var selection = reviewed ? fixture.Settings.ProtectExistingInstallers() : fixture.Settings;
        GogArchivePackageReceipt journal;
        GogArchivePackageReceipt replacement;
        DownloadJob[] jobs;
        string[] originals;
        if (route == "automatic-original")
        {
            var scope = await ApproveParts(fixture);
            replacement = journal = await fixture.Publish("11", "2", "replacement", originalOrder: scope);
            replacement = journal = await SeedHistoricalOriginalIntentAsync(fixture, replacement);
            jobs = [ArchiveProof(fixture, replacement, scope)];
            originals = [fixture.Root.GetPath("Archive", "Game", OriginalExe), fixture.Root.GetPath("Archive", "Game", OriginalBin)];
        }
        else if (route == "reviewed-original")
        {
            var (entry, part, target, _) = await PrepareManualOriginal(fixture, "setup_original_unknown");
            replacement = journal = target;
            var preview = await fixture.Store.PreviewReviewedCleanupAsync(selection, default);
            await SeedHistoricalReviewAsync(fixture, selection, preview, Assert.Single(preview.ManualRows));
            jobs = [];
            originals = [entry, part];
        }
        else
        {
            journal = await fixture.Publish("11", "1", "previous");
            replacement = await fixture.Publish("11", "2", "replacement", [journal]);
            jobs = reviewed ? [] : [Completion(selection, replacement, journal)];
            originals = journal.Files.Select(part => Path.Combine(fixture.Archive, journal.SourceDirectory, part.RelativePath)).ToArray();
        }

        var relativeReceipt = Path.Combine(journal.Assignment.RelativePath, journal.FileName);
        var receiptPath = Path.Combine(fixture.Archive, relativeReceipt);
        if (restart)
        {
            fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(selection));
            using (var queue = new DownloadQueueStore(fixture.Root.GetPath("downloads.json")))
            {
                queue.Load();
                queue.Save(jobs);
            }
            await RunChild("interrupt");
            AssertPreserved();
            await RunChild("fail");
            AssertPreserved();
            await RunChild("succeed");
        }
        else
        {
            var fail = true;
            var attempt = new CleanupIntentFault(receiptPath, () => fail, interrupt: false);
            var store = new GogArchiveManifestStore(attempt.Checkpoint);
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, await RunIntentCleanup(store, selection, reviewed, jobs));
            AssertPreserved();
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, await RunIntentCleanup(store, selection, reviewed, []));
            AssertPreserved();
            Assert.Equal(2, attempt.Failures);
            fail = false;
            Assert.Equal(GogArchiveCleanupRun.Finished, await RunIntentCleanup(store, selection, reviewed, []));
            attempt.AssertUnlinksFollowSyncedIntent(originals.Length);
        }
        Assert.All(originals, path => Assert.False(File.Exists(path)));
        Assert.True(File.Exists(fixture.PartPath(replacement)));

        void AssertPreserved()
        {
            Assert.True(CleanupIntentFault.HasPending(receiptPath));
            Assert.All(originals, path => Assert.True(File.Exists(path), path));
            Assert.True(File.Exists(fixture.PartPath(replacement)));
        }

        async Task RunChild(string action)
        {
            var root = fixture.Root.RootPath;
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = root
            };
            foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location,
                "--gog-archive-cleanup-probe", root, "intent-durability", route, relativeReceipt, action })
                info.ArgumentList.Add(argument);
            using var child = Process.Start(info)!;
            try
            {
                var output = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(action == "interrupt" ? "pending-renamed" : action, output);
                if (action != "interrupt")
                {
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(0, child.ExitCode);
                }
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (action == "interrupt")
                Assert.NotEqual(0, child.ExitCode);
        }
    }

    private static async Task<GogArchiveCleanupRun> RunIntentCleanup(GogArchiveManifestStore store,
        DownloadSettings selection, bool reviewed, IReadOnlyList<DownloadJob> jobs)
    {
        if (!reviewed)
            return await store.RunCleanupAsync(selection, jobs, () => true);
        var preview = await store.PreviewReviewedCleanupAsync(selection, default);
        return (await store.RemoveReviewedInstallerAsync(selection, preview, Assert.Single(preview.ManualRows),
            () => true, default)).Status;
    }

    private static async Task<int> RunCleanupIntentDurabilityProbeAsync(string[] args, string root, DownloadSettings selection)
    {
        var archive = Path.Combine(root, "Archive");
        var path = Path.GetFullPath(args[4], archive);
        if (!path.StartsWith(archive + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return 2;
        var action = args[5];
        var interrupt = action == "interrupt";
        var reviewed = args[3].StartsWith("reviewed-", StringComparison.Ordinal);
        var attempt = new CleanupIntentFault(path, () => action == "fail", interrupt);
        using var queue = new DownloadQueueStore(Path.Combine(root, "downloads.json"));
        var jobs = queue.Load().Jobs;
        var result = await RunIntentCleanup(new GogArchiveManifestStore(attempt.Checkpoint), selection, reviewed, interrupt ? jobs : []);
        Console.WriteLine(action);
        if (action == "fail")
        {
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, result);
            Assert.Equal(1, attempt.Failures);
            return 0;
        }
        Assert.Equal(GogArchiveCleanupRun.Finished, result);
        attempt.AssertUnlinksFollowSyncedIntent(2);
        return 0;
    }

    private sealed class CleanupIntentFault(string receiptPath, Func<bool> fail, bool interrupt)
    {
        private static readonly JsonSerializerOptions ReceiptJson = new(JsonSerializerDefaults.Web);
        private readonly List<bool> _confirmedBeforeUnlink = [];
        private bool _confirmed;
        internal int Failures { get; private set; }

        internal static bool HasPending(string path)
        {
            var receipt = JsonSerializer.Deserialize<GogArchivePackageReceipt>(File.ReadAllBytes(path), ReceiptJson)!;
            return HasIntent(receipt.Cleanup) || receipt.OriginalPublications().Any(publication =>
                publication.Originals.Any(original => HasIntent(original.Progress)));

            static bool HasIntent(GogArchiveCleanupProgress? progress) =>
                progress?.Steps.Any(step => step.State == GogArchiveCleanupStepState.Pending) == true;
        }

        internal void Checkpoint(GogArchiveManifestCheckpoint phase, string path)
        {
            if (phase == GogArchiveManifestCheckpoint.CleanupUnlinked)
            {
                _confirmedBeforeUnlink.Add(_confirmed);
                _confirmed = false;
            }
            if (path != Path.GetFileName(receiptPath) ||
                phase is not (GogArchiveManifestCheckpoint.BeforeDirectorySync or GogArchiveManifestCheckpoint.Synced) ||
                !HasPending(receiptPath))
                return;
            if (phase == GogArchiveManifestCheckpoint.Synced)
            {
                _confirmed = true;
                return;
            }
            if (interrupt)
            {
                Console.WriteLine("pending-renamed");
                Console.ReadLine();
            }
            if (fail())
            {
                Failures++;
                throw new IOException("Simulated failure of the receipt directory fsync after successful rename.");
            }
        }

        internal void AssertUnlinksFollowSyncedIntent(int count)
        {
            Assert.Equal(count, _confirmedBeforeUnlink.Count);
            Assert.All(_confirmedBeforeUnlink, confirmed => Assert.True(confirmed));
        }
    }
}
