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







}
