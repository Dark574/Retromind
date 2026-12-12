using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task PickerPresenceUsesCompleteLocalSetsAndUpdatesAfterPublicationWithoutReadingInstallers()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var complete = await fixture.Publish("11", "1.0", "complete");
        var missing = await fixture.Publish("22", "1.0", "missing a part");
        var shortened = await fixture.Publish("33", "1.0", "truncated part");
        File.Delete(Path.Combine(fixture.Archive, missing.SourceDirectory, missing.Files.Single(file => file.RelativePath.EndsWith(".bin")).RelativePath));
        File.WriteAllText(Path.Combine(fixture.Archive, shortened.SourceDirectory,
            shortened.Files.Single(file => file.RelativePath.EndsWith(".bin")).RelativePath), "short");

        var local = fixture.Root.CreateFile("Archive/Local/setup_local.exe", "unverified");
        var localPart = fixture.Root.CreateFile("Archive/Local/setup_local-1.bin", "unverified part");
        var incomplete = fixture.Root.CreateFile("Archive/Incomplete/setup_incomplete.exe", "unverified");
        var incompletePart = fixture.Root.CreateFile("Archive/Incomplete/setup_incomplete-2.bin", "gap");
        fixture.Root.CreateDirectory("Archive", "Empty");
        fixture.Root.CreateDirectory("Archive", "Unplugged");
        fixture.Root.CreateDirectory("Archive", "Family");
        await Save(new("44", "Local", "Local", InstallerSets: [new("Local", Path.GetFileName(local))]));
        await Save(new("55", "Empty", "Empty"));
        await Save(new("66", "Incomplete", "Incomplete", InstallerSets: [new("Incomplete", Path.GetFileName(incomplete))]));
        await Save(new("88", "Missing original", "Unplugged", InstallerSets: [new("Unplugged", "setup_missing.sh")]));
        await Save(new("93", "Family", "Family"));
        var dlc = await fixture.Publish("94", "1.0", "only a DLC", parent: "93");

        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(false), fixture.Store);
        var snapshots = new List<string[]>();
        model.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(GogArchiveInventoryViewModel.ArchivedGameIds))
                snapshots.Add(model.ArchivedGameIds.Order(StringComparer.Ordinal).ToArray());
        };
        using var reads = new GogArchiveManifestTests.OpenMonitor(
            [local, localPart, incomplete, incompletePart, fixture.PartPath(complete), fixture.PartPath(missing),
                fixture.PartPath(shortened), fixture.PartPath(dlc)]);
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(["11", "44"], Assert.Single(snapshots));
        Assert.Empty(api.RequestPaths);
        Assert.False(reads.HasActivity());

        var newPackage = await fixture.Publish("77", "1.0", "fresh archive");
        using var newReads = new GogArchiveManifestTests.OpenMonitor([fixture.PartPath(newPackage)]);
        model.ArchivePublished();
        await model.LoadAssignments.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["11", "44", "77"], snapshots.Last());
        Assert.Empty(api.RequestPaths);
        Assert.False(reads.HasActivity());
        Assert.False(newReads.HasActivity());

        async Task Save(GogArchiveAssignment assignment) =>
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await fixture.Store.SaveAsync(fixture.Settings,
                await fixture.Store.LoadAsync(fixture.Settings), assignment)).Status);
    }
}
