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
            if (change.PropertyName == nameof(GogArchiveInventoryViewModel.InstallerPresence))
                snapshots.Add(new[] { "11", "22", "33", "44", "55", "66", "77", "88", "93" }
                    .Where(model.InstallerPresence.AllComplete).ToArray());
        };
        using var reads = new GogArchiveManifestTests.OpenMonitor(
            [local, localPart, incomplete, incompletePart, fixture.PartPath(complete), fixture.PartPath(missing),
                fixture.PartPath(shortened), fixture.PartPath(dlc)]);
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(["11"], Assert.Single(snapshots));
        Assert.Equal(GogArchivePresenceState.Unknown, Assert.Single(model.InstallerPresence["44"]).State);
        Assert.Equal(GogArchivePresenceState.Incomplete, Assert.Single(model.InstallerPresence["66"]).State);
        Assert.Equal(["setup_incomplete-1.bin"], Assert.Single(model.InstallerPresence["66"]).MissingParts);
        Assert.Equal(GogArchivePresenceState.Missing, Assert.Single(model.InstallerPresence["93"]).State);
        Assert.Equal(GogArchivePresenceState.Complete, Assert.Single(model.InstallerPresence["94"]).State);
        Assert.Empty(api.RequestPaths);
        Assert.False(reads.HasActivity());

        var newPackage = await fixture.Publish("77", "1.0", "fresh archive");
        using var newReads = new GogArchiveManifestTests.OpenMonitor([fixture.PartPath(newPackage)]);
        await NotifyArchiveAndWait(model);
        Assert.Equal(["11", "77"], snapshots.Last());
        Assert.Empty(api.RequestPaths);
        Assert.False(reads.HasActivity());
        Assert.False(newReads.HasActivity());

        async Task Save(GogArchiveAssignment assignment) =>
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await fixture.Store.SaveAsync(fixture.Settings,
                await fixture.Store.LoadAsync(fixture.Settings), assignment)).Status);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(3, "")]
    [InlineData(3, "0")]
    [InlineData(3, "1")]
    [InlineData(3, "2")]
    [InlineData(3, "3")]
    [InlineData(3, "23")]
    [InlineData(3, "123")]
    [InlineData(3, "0123")]
    public async Task DocumentedInstallerPartsAreIndependentOfTheObservedNumbering(int binParts, string absent)
    {
        using var fixture = new Fixture();
        var receipt = await fixture.Publish("11", "1.0", "original", binParts: binParts);
        var directory = Path.Combine(fixture.Archive, receipt.SourceDirectory);
        var missing = absent.Select(number => number == '0' ? "setup.exe" : $"setup-{number}.bin").ToArray();
        foreach (var name in missing)
            File.Delete(Path.Combine(directory, name));
        // Unrelated modifications do not alter the documented parts of an installer.
        File.WriteAllText(Path.Combine(directory, "community-patch.exe"), "different installer");
        File.WriteAllText(Path.Combine(directory, "mod.bin"), "extra content");
        using var reads = new GogArchiveManifestTests.OpenMonitor(receipt.Files.Where(file => !missing.Contains(file.RelativePath))
            .Select(file => Path.Combine(directory, file.RelativePath)).ToArray());
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var presence = Assert.Single(preview.InstallerPresence["11"]);
        var expected = absent.Length == 0 ? GogArchivePresenceState.Complete : absent.Length == binParts + 1
            ? GogArchivePresenceState.Missing : GogArchivePresenceState.Incomplete;
        Assert.Equal(expected, presence.State);
        Assert.Equal(missing.Order(StringComparer.Ordinal), presence.MissingParts!.Order(StringComparer.Ordinal));
        Assert.False(reads.HasActivity());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalObservationNeverProvesCompletenessAndAnIgnoredPartStaysVisible(bool ignorePart)
    {
        using var fixture = new Fixture();
        await ApproveParts(fixture);
        var path = fixture.Root.GetPath("Archive/Game/" + OriginalBin);
        if (ignorePart)
        {
            var manifest = await fixture.Store.LoadAsync(fixture.Settings);
            GogArchiveLocalCheckTests.RestoreOldIgnores(manifest, new("Game", [OriginalBin]));
        }
        else
            File.Delete(path);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var presence = Assert.Single(preview.InstallerPresence["11"]);
        Assert.Equal(ignorePart ? GogArchivePresenceState.Unassessable : GogArchivePresenceState.Unknown, presence.State);
        if (!ignorePart)
            Assert.Equal([OriginalBin], presence.MissingParts);
        Assert.False(preview.InstallerPresence.AllComplete("11"));
    }

    [Theory]
    [InlineData("size")]
    [InlineData("mode")]
    [InlineData("link")]
    public async Task ChangedOrUnreadableReceiptPartsKeepTheGameVisibleEvenWithOtherCompleteVariants(string change)
    {
        using var fixture = new Fixture();
        var incomplete = await fixture.Publish("11", "1.0", "original", binParts: 3);
        var complete = await fixture.Publish("11", "2.0", "other version", language: "de", binParts: 3);
        var linux = await fixture.Publish("11", "2.0", "Linux version", platform: GogInstallPlatform.Linux);
        var dlc = await fixture.Publish("22", "1.0", "DLC", parent: "11");
        var path = Path.Combine(fixture.Archive, incomplete.SourceDirectory, "setup-3.bin");
        if (change == "mode")
            File.SetUnixFileMode(path, UnixFileMode.None);
        else if (change == "link")
        {
            File.Delete(path);
            File.CreateSymbolicLink(path, fixture.PartPath(complete));
        }
        else
            File.WriteAllText(path, "short");

        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        foreach (var receipt in new[] { complete, linux, dlc })
            Assert.Equal(GogArchivePresenceState.Complete, Assert.Single(preview.InstallerPresence[receipt.Assignment.ProductId],
                set => set.Receipt?.GenerationId == receipt.GenerationId).State);
        Assert.Equal(change == "size" ? GogArchivePresenceState.Incomplete : GogArchivePresenceState.Unassessable,
            Assert.Single(preview.InstallerPresence["11"], set => set.Receipt?.GenerationId == incomplete.GenerationId).State);
        Assert.False(preview.InstallerPresence.AllComplete("11"));
        Assert.True(preview.InstallerPresence.AllComplete("22"));
    }

    [Fact]
    public async Task PrivateMount_PickerPresenceDoesNotSurviveAnArchiveVolumeSwap()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true);
        await fixture.Publish("11", "1.0", "old", binParts: 3);
        var previous = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.True(previous.InstallerPresence.AllComplete("11"));
        var replacement = fixture.Root.CreateDirectory("Replacement");
        fixture.Unmount(lazy: true);
        GogArchiveManifestTests.MountCommand("mount", "--bind", replacement, fixture.Archive);
        try
        {
            var current = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
            Assert.False(current.InstallerPresence.Available);
            Assert.False(previous.InstallerPresence.Matches(current.Overview));
            Assert.False(current.InstallerPresence.AllComplete("11"));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", fixture.Archive); }
    }
}
