using System.Globalization;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveBackupTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveRecoveryViewTests
{
    [Fact]
    public async Task OpeningReportsDatesAndMetadataIssuesAndUsesTheExistingSelectiveRestore()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        var installer = root.CreateFile("archive/Game/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var receipt = Saved(await Adopt(api, setup));
        var receiptPath = Assert.Single(ReceiptPaths(root));

        root.CreateDirectory("archive", "Other");
        await GogArchiveManifestTests.Save(setup.Store, setup.Settings, await setup.Store.LoadAsync(setup.Settings),
            new GogArchiveAssignment("456", "Other", "Other"));
        var previousDate = new DateTimeOffset(2026, 12, 9, 8, 30, 0, TimeSpan.Zero);
        File.SetLastWriteTimeUtc(GogArchiveManifestTests.Backup(root), previousDate.UtcDateTime);
        var capture = previousDate.AddHours(1);
        var service = new MetadataBackupService(root.RootPath, () => capture, setup.Store);
        var full = await service.CreateBackupAsync(Content(setup.Settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, full.Archive.Status);
        Assert.NotNull(full.Archive.ArchiveId);
        root.CreateFile("archive/Game/.retromind-gog-archive-package-invalid.json", "{");
        capture = capture.AddHours(1);
        var partial = await service.CreateBackupAsync(Content(setup.Settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Partial, partial.Archive.Status);

        var foreignPath = root.CreateDirectory("foreign");
        root.CreateDirectory("foreign", "Game");
        var foreign = GogArchiveVolume.Confirm(new() { GogArchiveDirectory = foreignPath });
        await GogArchiveManifestTests.Save(setup.Store, foreign, await setup.Store.LoadAsync(foreign),
            new GogArchiveAssignment("123", "Game", "Game"));
        capture = capture.AddHours(1);
        var otherBackup = await service.CreateBackupAsync(Content(foreign), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, otherBackup.Archive.Status);
        Assert.NotEqual(full.Archive.ArchiveId, otherBackup.Archive.ArchiveId);

        var requests = api.RequestPaths.ToArray();
        using var monitor = new GogArchiveManifestTests.OpenMonitor([installer]);
        var prompts = new List<string>();
        var launchCount = 0;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            message => { prompts.Add(message); return Task.FromResult(false); }, setup.Store, backupService: service,
            openBackupRestore: async id =>
            {
                launchCount++;
                Assert.Equal(full.Archive.ArchiveId, id);
                var dialog = new MetadataBackupViewModel(service, null, null, false, () => setup.Settings, archiveOnlyId: id);
                await dialog.LoadAsync();
                Assert.True(dialog.IsArchiveOnly);
                Assert.Equal(2, dialog.Backups.Count);
                Assert.Equal(full.FilePath, dialog.SelectedBackup?.Backup.FilePath);
                Assert.False(dialog.RestoreBackupCommand.CanExecute(null));
                Assert.False(dialog.CreateBackupCommand.CanExecute(null));
                Assert.True(dialog.HasArchiveReview);
                var entry = Assert.Single(dialog.ArchiveRows, row => row.CanSelect);
                Assert.Equal(receipt.FileName, Path.GetFileName(entry.Entry.Path));
                Assert.False(dialog.ApplyArchiveCommand.CanExecute(null));
                entry.Chosen = true;
                var accept = false;
                dialog.RequestConfirmation += message => { prompts.Add(message); return Task.FromResult(accept); };
                await dialog.ApplyArchiveCommand.ExecuteAsync(null);
                Assert.False(File.Exists(receiptPath));
                accept = true;
                await dialog.ApplyArchiveCommand.ExecuteAsync(null);
                var restored = Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts);
                Assert.Equal(receipt.GenerationId, restored.GenerationId);
                Assert.Equal(receipt.VerifiedUtc, restored.VerifiedUtc);
                Assert.Equal(receipt.Files.Select(file => file.Sha256), restored.Files.Select(file => file.Sha256));
            });
        await model.LoadAssignments.ExecuteAsync(null);
        await model.OpenRecovery.ExecuteAsync(null);
        Assert.True(model.IsRecoveryPage);
        Assert.Equal("1", model.RecoveryRecordedSets);
        Assert.Equal("1", model.RecoveryIssueCount);
        Assert.Single(model.RecoveryIssues);
        Assert.Contains(previousDate.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), model.RecoveryPreviousSummary);
        Assert.Contains(full.Archive.CapturedUtc!.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), model.RecoveryBackupSummary);
        Assert.True(model.RestoreManifest.CanExecute(null));
        Assert.False(model.HasReconstruction);
        Assert.Empty(model.RecoveryRows);

        var manifestBefore = File.ReadAllBytes(GogArchiveManifestTests.Primary(root));
        await model.RestoreManifest.ExecuteAsync(null);
        Assert.Contains(GogArchiveStrings.Get("Recovery.RevokeAll", "Existing automatic removal approvals will be invalidated."), Assert.Single(prompts));
        Assert.Equal(manifestBefore, File.ReadAllBytes(GogArchiveManifestTests.Primary(root)));

        File.Delete(receiptPath);
        Assert.True(model.OpenBackupRestore.CanExecute(null));
        await model.OpenBackupRestore.ExecuteAsync(null);
        Assert.Equal(1, launchCount);
        Assert.Equal(3, prompts.Count);
        Assert.Contains(GogArchiveStrings.Get("Recovery.RevokeAffected", "Automatic removal approvals for affected installers will be invalidated."),
            prompts.Last());
        Assert.Equal("1", model.RecoveryRecordedSets);
        Assert.Equal(requests, api.RequestPaths);
        Assert.False(monitor.HasActivity());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ReconstructionOnlyShowsChoicesAfterReviewAndWritesOnlyTheConfirmedAssignments(bool damaged, bool hasPrevious)
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11", "22"], ["11", "22"]);
        api.AddProduct("11", "One", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", "one")));
        api.AddProduct("22", "Two", [], api.Group("linux", "en", "two", "1", api.Part("setup.sh", "two")));
        var first = root.CreateFile("archive/One/setup.sh", "one");
        var second = root.CreateFile("archive/Two/setup.sh", "two");
        var setup = await Prepare(root, api, new("11", "One", "One"), new("22", "Two", "Two"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        if (!hasPrevious)
            File.Delete(GogArchiveManifestTests.Backup(root));
        var manifest = GogArchiveManifestTests.Primary(root);
        if (damaged) File.WriteAllText(manifest, "{");
        else File.Delete(manifest);
        var requests = api.RequestPaths.ToArray();
        var accept = false;
        string? confirmation = null;
        using var monitor = new GogArchiveManifestTests.OpenMonitor([first, second]);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            message => { confirmation = message; return Task.FromResult(accept); }, setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        await model.OpenRecovery.ExecuteAsync(null);
        Assert.True(model.HasReconstruction);
        Assert.Equal(hasPrevious, model.HasPreviousManifest);
        Assert.Empty(model.RecoveryRows);
        Assert.Equal("2", model.RecoveryRecordedSets);

        model.ReviewReconstruction.Execute(null);
        Assert.False(model.RecoverSelected.CanExecute(null));
        Assert.Equal(2, model.RecoveryRows.Count);
        model.RecoveryRows.Single(row => row.Proposal.Assignment.ProductId == "22").Chosen = true;
        await model.RecoverSelected.ExecuteAsync(null);
        Assert.Equal(damaged, File.Exists(manifest));
        if (damaged) Assert.Equal("{", File.ReadAllText(manifest));
        Assert.Contains(GogArchiveStrings.Get("Recovery.RevokeAll", "Existing automatic removal approvals will be invalidated."), confirmation);

        accept = true;
        await model.RecoverSelected.ExecuteAsync(null);
        Assert.Equal("22", Assert.Single((await setup.Store.LoadAsync(setup.Settings)).Assignments).ProductId);
        Assert.False(model.HasReconstruction);
        Assert.Empty(model.RecoveryRows);
        Assert.False(monitor.HasActivity());
        Assert.Equal(requests, api.RequestPaths);
    }

    [Fact]
    public async Task MissingMediumReportsAnUnknownInventoryAndNeverOffersLocalWrites()
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var setup = await Prepare(root, api);
        Directory.Move(root.GetPath("archive"), root.GetPath("disconnected"));
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("The view must not offer a write."), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        await model.OpenRecovery.ExecuteAsync(null);
        Assert.True(model.HasRecoveryOverview);
        Assert.Equal(GogArchiveStrings.Get("Recovery.Unknown", "Could not determine"), model.RecoveryRecordedSets);
        Assert.True(model.ShowNoRecoverySource);
        Assert.False(model.HasPreviousManifest);
        Assert.False(model.HasReconstruction);
        Assert.Empty(model.RecoveryRows);
        Assert.Empty(api.RequestPaths);
    }
}
