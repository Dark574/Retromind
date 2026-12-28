using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests(ITestOutputHelper output)
{
    private const string ShelfItemId = "shelf-game";
    private const string NewShelfColor = "#D39059";
    private static readonly ShelfPackaging OriginalShelfPackaging = new("dvd", Thickness: .19,
        Orientation: "square", UseModelColor: true);

    [Fact]
    public async Task ShelfColorPublicationConfirmsOnlyTheDurablySavedPendingInstallation()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(temp.GetPath("starts"), "save-pending");
        using var http = new HttpClient(transport, disposeHandler: false);
        var other = CreateShelfItem();
        var originalOther = JsonSerializer.SerializeToNode(other)!;
        var editedOther = ExpectedShelfItem(other);
        var (settings, job, revision) = await SeedAsync(temp, http, "save-pending", repair: false, archive: false,
            additionalItem: other);
        var libraryFile = temp.GetPath(MediaDataService.FileName);
        var originalLibrary = File.ReadAllBytes(libraryFile);
        var saveBlocker = temp.CreateDirectory("retromind_tree.tmp");
        var staging = GogInstallerArchive.GetKnownStagingDirectory(job)!;
        var downloads = transport.Downloads;
        var publications = new List<ShelfPublication>();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        InstalledGameVersion proof;

        await using (var desktop = await DesktopSession.StartAsync(temp, settings, http, accept: true, itemId: job.ItemId,
                         observePublication: snapshot => RecordPublication(temp, staging, publications, snapshot),
                         queueCheckpoint: step =>
                         {
                             if (step == DownloadQueueCheckpoint.Synced &&
                                 ReadStoredJob(temp) is { State: DownloadState.Completed, Reason: DownloadReason.None,
                                     PendingInstallation: null })
                                 confirmation.TrySetResult(File.Exists(Path.Combine(staging, "setup.sh")));
                         }))
        {
            var shelfItem = FindShelfItem(desktop.Roots);
            var result = await desktop.RequestAsync(job, repair: false);
            proof = Assert.IsType<InstalledGameVersion>(StoreInstallationReceipt.Read(desktop.Item));
            Assert.NotNull(proof.Receipt);
            Assert.Equal(revision, proof.Revision);
            Assert.Equal(proof.Receipt, result.PendingInstallation);
            Assert.Equal(proof.Receipt, desktop.ReceiptWhenSaveFailed);
            Assert.Equal("Persistence.SaveFailed", Assert.Single(desktop.Errors.WarningsAndErrors).Code);
            await CheckStillPending("Installation completed, library write failed");

            Assert.True(await CommitShelfColorAsync(desktop, shelfItem, color: null).WaitAsync(Timeout));
            await CheckStillPending("Empty shelf edit");

            var error = await Record.ExceptionAsync(() =>
                CommitShelfColorAsync(desktop, shelfItem, NewShelfColor).WaitAsync(Timeout));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            await CheckStillPending("Shelf color write failed");

            Directory.Delete(saveBlocker);
            Assert.True(await CommitShelfColorAsync(desktop, shelfItem, NewShelfColor).WaitAsync(Timeout));

            var publication = Assert.Single(publications);
            Assert.Equal(1, desktop.Publications);
            Assert.Equal(proof, StoreInstallationReceipt.Read(FindRootItem(publication.Snapshot, job.ItemId)));
            AssertShelfItem(editedOther, FindShelfItem(publication.Snapshot));
            Assert.Equal(proof, StoreInstallationReceipt.Read(FindRootItem(publication.OnDisk, job.ItemId)));
            AssertShelfItem(editedOther, FindShelfItem(publication.OnDisk));
            AssertPendingJob(job, proof.Receipt!, publication.QueueJob);
            Assert.True(publication.HasInstaller);
            Assert.True(await confirmation.Task.WaitAsync(Timeout));

            await CheckConfirmed(desktop, "Shelf color saved and pending installation confirmed");
            await WaitForStagingReleaseAsync(job);
            using (var timeout = new CancellationTokenSource(Timeout))
                while (ReadShelfQueue(temp).PendingGogStaging?.Any(release => release.JobId == job.Id) == true)
                    await Task.Delay(20, timeout.Token);
            Assert.False(Directory.Exists(staging));
            WriteShelfStep("Staging released before restart", desktop, shelfItem, staging, transport);

            async Task CheckStillPending(string step)
            {
                Assert.Empty(publications);
                Assert.Equal(0, desktop.Publications);
                Assert.False(confirmation.Task.IsCompleted);
                Assert.Equal(proof, StoreInstallationReceipt.Read(desktop.Item));
                Assert.Equal(originalLibrary, File.ReadAllBytes(libraryFile));
                AssertShelfItem(originalOther, shelfItem);
                var reloaded = await new MediaDataService().LoadAsync();
                Assert.Null(StoreInstallationReceipt.Read(FindRootItem(reloaded, job.ItemId)));
                AssertShelfItem(originalOther, FindShelfItem(reloaded));
                AssertPendingShelfState(temp, desktop, job, proof.Receipt!, staging);
                Assert.Equal((1, downloads), (transport.Starts, transport.Downloads));
                WriteShelfStep(step, desktop, shelfItem, staging, transport);
            }
        }

        await using (var reopened = await DesktopSession.StartAsync(temp, settings, http, accept: false, itemId: job.ItemId))
        {
            await CheckConfirmed(reopened, "Profile reopened");
            Assert.Equal(0, reopened.Publications);
            Assert.Empty(reopened.StatesAtDialog);
            Assert.Empty(reopened.UnexpectedWindows);
            Assert.False(Directory.Exists(staging));
            WriteShelfStep("Profile reopened", reopened, FindShelfItem(reopened.Roots), staging, transport);
        }
        Assert.Empty(transport.UnexpectedRequests);

        async Task CheckConfirmed(DesktopSession desktop, string step)
        {
            var saved = await new MediaDataService().LoadAsync();
            Assert.Equal(proof, StoreInstallationReceipt.Read(FindRootItem(saved, job.ItemId)));
            AssertShelfItem(editedOther, FindShelfItem(saved));
            Assert.Equal(proof, StoreInstallationReceipt.Read(desktop.Item));
            AssertShelfItem(editedOther, FindShelfItem(desktop.Roots));
            Assert.Equal((job.Id, DownloadState.Completed, DownloadReason.None, (StoreInstallationReceipt?)null),
                (desktop.CurrentJob.Id, desktop.CurrentJob.State, desktop.CurrentJob.Reason, desktop.CurrentJob.PendingInstallation));
            Assert.Equal(JsonSerializer.Serialize(desktop.CurrentJob), JsonSerializer.Serialize(ReadStoredJob(temp)));
            Assert.Equal((1, downloads), (transport.Starts, transport.Downloads));
            output.WriteLine(step);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("duplicate")]
    public async Task ShelfColorPublicationDoesNotConfirmAnUnprovenPendingInstallation(string evidence)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(temp.GetPath("starts"), "save-pending");
        using var http = new HttpClient(transport, disposeHandler: false);
        var other = CreateShelfItem();
        var editedOther = ExpectedShelfItem(other);
        var (settings, job, _) = await SeedAsync(temp, http, "save-pending", repair: false, archive: false,
            additionalItem: other);
        var saveBlocker = temp.CreateDirectory("retromind_tree.tmp");
        var staging = GogInstallerArchive.GetKnownStagingDirectory(job)!;
        var downloads = transport.Downloads;
        var publications = new List<ShelfPublication>();
        InstalledGameVersion proof;
        InstalledGameVersion? publishedProof;

        await using (var desktop = await DesktopSession.StartAsync(temp, settings, http, accept: true, itemId: job.ItemId,
                         observePublication: snapshot => RecordPublication(temp, staging, publications, snapshot)))
        {
            var result = await desktop.RequestAsync(job, repair: false);
            proof = Assert.IsType<InstalledGameVersion>(StoreInstallationReceipt.Read(desktop.Item));
            Assert.NotNull(proof.Receipt);
            Assert.Equal(proof.Receipt, result.PendingInstallation);
            AssertPendingShelfState(temp, desktop, job, proof.Receipt!, staging);
            Assert.Empty(publications);
            Assert.Equal("Persistence.SaveFailed", Assert.Single(desktop.Errors.WarningsAndErrors).Code);

            await UiThreadHelper.InvokeAsync(() =>
            {
                switch (evidence)
                {
                    case "missing":
                        desktop.Item.CustomFields.Remove(CustomFieldKeyHelper.StoreInstallationReceipt);
                        break;
                    case "foreign":
                        desktop.Item.CustomFields[CustomFieldKeyHelper.StoreInstallationReceipt] = "1234567890abcdef1234567890abcdef";
                        break;
                    case "duplicate":
                        desktop.Roots[0].Children.Add(new("Second category")
                        {
                            Id = "ambiguous-shelf-category",
                            Items = [new MediaItem("Duplicate game ID") { Id = job.ItemId }]
                        });
                        break;
                }
            });
            publishedProof = StoreInstallationReceipt.Read(desktop.Item);
            if (evidence == "missing")
                Assert.Null(publishedProof);
            else if (evidence == "foreign")
            {
                Assert.NotNull(publishedProof?.Receipt);
                Assert.NotEqual(proof.Receipt!.Token, publishedProof.Receipt.Token);
                Assert.Equal(proof, publishedProof with { Receipt = publishedProof.Receipt with { Token = proof.Receipt.Token } });
            }
            else
                Assert.Equal(proof, publishedProof);

            Directory.Delete(saveBlocker);
            var shelfItem = FindShelfItem(desktop.Roots);
            Assert.True(await CommitShelfColorAsync(desktop, shelfItem, NewShelfColor).WaitAsync(Timeout));
            Assert.Equal(1, desktop.Publications);
            var publication = Assert.Single(publications);
            AssertPendingJob(job, proof.Receipt!, publication.QueueJob);
            Assert.True(publication.HasInstaller);
            CheckLibrary(publication.Snapshot);
            CheckLibrary(publication.OnDisk);
            CheckLibrary(await new MediaDataService().LoadAsync());
            AssertShelfItem(editedOther, shelfItem);
            AssertPendingShelfState(temp, desktop, job, proof.Receipt!, staging);
            Assert.Equal((1, downloads), (transport.Starts, transport.Downloads));
            WriteShelfStep($"Published with {evidence} evidence", desktop, shelfItem, staging, transport);
        }

        await using (var reopened = await DesktopSession.StartAsync(temp, settings, http, accept: false, itemId: job.ItemId))
        {
            CheckLibrary(reopened.Roots);
            Assert.Equal(0, reopened.Publications);
            Assert.Empty(reopened.StatesAtDialog);
            Assert.Empty(reopened.UnexpectedWindows);
            AssertPendingShelfState(temp, reopened, job, proof.Receipt!, staging);
            Assert.Equal((1, downloads), (transport.Starts, transport.Downloads));
            WriteShelfStep($"Reopened with {evidence} evidence", reopened, FindShelfItem(reopened.Roots), staging, transport);
        }
        Assert.Empty(transport.UnexpectedRequests);

        void CheckLibrary(ObservableCollection<MediaNode> roots)
        {
            var root = Assert.Single(roots);
            Assert.Equal(publishedProof, StoreInstallationReceipt.Read(FindRootItem(roots, job.ItemId)));
            AssertShelfItem(editedOther, FindShelfItem(roots));
            if (evidence == "duplicate")
            {
                var duplicate = Assert.Single(Assert.Single(root.Children).Items);
                Assert.Equal(job.ItemId, duplicate.Id);
                Assert.Null(StoreInstallationReceipt.Read(duplicate));
            }
            else
                Assert.Empty(root.Children);
        }
    }

    private static MediaItem CreateShelfItem() => new("Other shelf game")
    {
        Id = ShelfItemId,
        Description = "Synthetic media metadata",
        Tags = ["fixture", "plastic"],
        ShelfPackaging = OriginalShelfPackaging,
        CustomFields = { ["Fixture.Note"] = "keep this value" }
    };

    private static JsonNode ExpectedShelfItem(MediaItem item)
    {
        var expected = JsonSerializer.SerializeToNode(item)!;
        expected[nameof(MediaItem.ShelfPackaging)] = JsonSerializer.SerializeToNode(
            OriginalShelfPackaging with { PlasticColor = NewShelfColor, UseModelColor = false });
        return expected;
    }

    private static MediaItem FindRootItem(ObservableCollection<MediaNode> roots, string id) =>
        Assert.Single(Assert.Single(roots).Items, item => item.Id == id);

    private static MediaItem FindShelfItem(ObservableCollection<MediaNode> roots) => FindRootItem(roots, ShelfItemId);

    private static void AssertShelfItem(JsonNode expected, MediaItem actual) =>
        Assert.Equal(expected.ToJsonString(), JsonSerializer.SerializeToNode(actual)!.ToJsonString());

    private static Task<bool> CommitShelfColorAsync(DesktopSession desktop, MediaItem item, string? color) =>
        desktop.Tracker.CommitShelfEditAsync(() =>
        {
            var editor = new ShelfPackagingEditor(new DesktopShelfPreferences(() => desktop.Roots, null), item: item);
            if (color != null)
                editor.ChooseColor(color);
            var packaging = editor.BuildPatch().ApplyTo(item.ShelfPackaging);
            return new(packaging == item.ShelfPackaging ? new Dictionary<MediaItem, ShelfPackaging?>() :
                new Dictionary<MediaItem, ShelfPackaging?> { [item] = packaging });
        });

    private static void AssertPendingJob(DownloadJob original, StoreInstallationReceipt proof, DownloadJob current) =>
        Assert.Equal((original.Id, DownloadKind.Update, DownloadState.Completed, DownloadReason.SavePending, proof),
            (current.Id, current.Kind, current.State, current.Reason, current.PendingInstallation));

    private static DownloadQueueStore.QueueState ReadShelfQueue(TemporaryDirectory temp) =>
        JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(QueuePath(temp)))!;

    private static void AssertPendingShelfState(TemporaryDirectory temp, DesktopSession desktop, DownloadJob job,
        StoreInstallationReceipt proof, string staging)
    {
        AssertPendingJob(job, proof, desktop.CurrentJob);
        var queue = ReadShelfQueue(temp);
        var storedJob = Assert.Single(queue.Jobs);
        AssertPendingJob(job, proof, storedJob);
        var release = Assert.Single(queue.PendingGogStaging ?? []);
        Assert.Equal(job.Id, release.JobId);
        Assert.True(release.IsStillNeededBy(storedJob));
        Assert.True(File.Exists(Path.Combine(staging, "setup.sh")));
    }

    private static void RecordPublication(TemporaryDirectory temp, string staging,
        List<ShelfPublication> publications, ObservableCollection<MediaNode> snapshot) =>
        publications.Add(new(snapshot, MediaDataService.ReadValidatedLibrary(File.ReadAllText(temp.GetPath(MediaDataService.FileName))),
            ReadStoredJob(temp), File.Exists(Path.Combine(staging, "setup.sh"))));

    private void WriteShelfStep(string step, DesktopSession desktop, MediaItem other, string staging, GogResponses transport)
    {
        var job = desktop.CurrentJob;
        output.WriteLine($"{step} | {job.State}/{job.Reason} | pending receipt: {job.PendingInstallation != null} | " +
            $"color: {other.ShelfPackaging!.PlasticColor ?? "model default"} | publications: {desktop.Publications} | " +
            $"installer starts: {transport.Starts} | downloads: {transport.Downloads} | staging exists: {Directory.Exists(staging)}");
    }

    private sealed record ShelfPublication(ObservableCollection<MediaNode> Snapshot, ObservableCollection<MediaNode> OnDisk,
        DownloadJob QueueJob, bool HasInstaller);
}
