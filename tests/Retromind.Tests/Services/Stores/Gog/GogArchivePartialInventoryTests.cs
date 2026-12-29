using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialInventoryReevaluatesArchiveWideProtection(bool repairFromFullInventory)
    {
        using var fixture = new Fixture();
        var (old, next) = await PublishPair(fixture);
        var other = await fixture.Publish("22", "1", "independent");
        var a = old.Assignment.RelativePath;
        var b = other.Assignment.RelativePath;
        Assert.NotEqual(a, b);
        var path = ReceiptPath(fixture, other);
        var valid = File.ReadAllBytes(path);
        var initial = await fixture.Store.InventoryAsync(fixture.Settings, default);
        var candidate = Find(initial, old);
        Assert.True(candidate.IsCandidate);
        Assert.Equal(next.GenerationId, candidate.Replacement?.GenerationId);
        Assert.Equal(old.Files.Sum(part => part.Size), initial.PotentialBytes);
        Assert.True(initial.PotentialBytes > 0);

        EditReceipt(fixture, other, json => json["files"]![0]!["size"] = 0);
        var damaged = await fixture.Store.InventoryAsync(fixture.Settings, default);
        Assert.Equal(GogArchiveReceiptProblem.Conflicting, Assert.Single(damaged.Overview.Issues).Problem);
        Assert.Equal(GogArchiveCleanupReason.ArchiveChanged, Find(damaged, old).Reason);
        Assert.False(Find(damaged, old).IsCandidate);
        Assert.Equal(0, damaged.PotentialBytes);

        var previous = repairFromFullInventory ? damaged : await Refresh(initial, damaged);
        File.WriteAllBytes(path, valid);
        var restored = await fixture.Store.InventoryAsync(fixture.Settings, default);
        Assert.Empty(restored.Overview.Issues);
        Assert.True(Find(restored, old).IsCandidate);
        Assert.Equal(initial.PotentialBytes, restored.PotentialBytes);
        await Refresh(previous, restored);

        async Task<GogArchiveCleanupPreview> Refresh(GogArchiveCleanupPreview before, GogArchiveCleanupPreview full)
        {
            var untouched = new[] { a, old.SourceDirectory, next.SourceDirectory }.Distinct()
                .Select(folder => Path.Combine(fixture.Archive, folder))
                .Concat([ReceiptPath(fixture, old), ReceiptPath(fixture, next)])
                .Concat(fixture.PayloadPaths()).ToArray();
            using var monitor = new GogArchiveManifestTests.OpenMonitor(untouched.Append(path));
            var partial = await fixture.Store.InventoryAsync(fixture.Settings, default,
                previous: before, changedFolders: new HashSet<string> { b });
            var opens = monitor.CountOpens();
            Assert.True(opens[path] > 0);
            Assert.All(untouched, file => Assert.Equal(0, opens[file]));
            Assert.Same(before.Overview.Directories[a], partial.Overview.Directories[a]);
            Assert.NotSame(before.Overview.Directories[b], partial.Overview.Directories[b]);
            Assert.Equal(Find(full, old).Reason, Find(partial, old).Reason);
            AssertInventoryMatches(full, partial);
            return partial;
        }
    }

    [Fact]
    public async Task PartialInventoryReevaluatesArchiveWideProtectionWithCompletedRemoval()
    {
        using var fixture = new Fixture();
        var (old, replacement) = await PublishPair(fixture);
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, replacement, old)], () => true));
        var other = await fixture.Publish("22", "1", "independent");
        var full = await fixture.Store.InventoryAsync(fixture.Settings, default);
        Assert.Contains(old.GenerationId, full.RemovedGenerations);
        Assert.NotEmpty(Find(full, old).Presence!);
        var previous = full;
        foreach (var changed in new[] { other, replacement })
        {
            var folder = changed.Assignment.RelativePath;
            var partial = await fixture.Store.InventoryAsync(fixture.Settings, default,
                previous: previous, changedFolders: new HashSet<string> { folder });
            var unchanged = changed == other ? replacement.Assignment.RelativePath : other.Assignment.RelativePath;
            Assert.Same(previous.Overview.Directories[unchanged], partial.Overview.Directories[unchanged]);
            AssertInventoryMatches(full, partial);
            previous = partial;
        }
    }

    private static void AssertInventoryMatches(GogArchiveCleanupPreview full, GogArchiveCleanupPreview partial)
    {
        Assert.Equal(full.PotentialBytes, partial.PotentialBytes);
        Assert.Equal(full.Consent, partial.Consent);
        Assert.Equal(full.Overview.Issues, partial.Overview.Issues);
        Assert.Equal(full.Rows.Count, partial.Rows.Count);
        foreach (var expected in full.Rows)
        {
            var row = Find(partial, expected.Previous);
            Assert.Equal(expected.Replacement?.GenerationId, row.Replacement?.GenerationId);
            Assert.Equal(expected.Reason, row.Reason);
            Assert.Equal(expected.Status, row.Status);
            Assert.Equal(expected.CanCheck, row.CanCheck);
            Assert.Equal(expected.IsCandidate, row.IsCandidate);
            Assert.Equal(expected.ImportedConsent, row.ImportedConsent);
            Assert.Equal(expected.DocumentedBytes, row.DocumentedBytes);
            Assert.Equal(expected.Presence?.OrderBy(pair => pair.Key), row.Presence?.OrderBy(pair => pair.Key));
        }

        Assert.True(full.RemovedGenerations.SetEquals(partial.RemovedGenerations));
        Assert.True(partial.InstallerPresence.Matches(partial.Overview));
        foreach (var assignment in full.Overview.Manifest.Assignments)
        {
            var product = assignment.ProductId;
            var expected = full.InstallerPresence[product].OrderBy(s => s.Receipt?.GenerationId).ThenBy(s => s.File).ToArray();
            var actual = partial.InstallerPresence[product].OrderBy(s => s.Receipt?.GenerationId).ThenBy(s => s.File).ToArray();
            Assert.Equal(expected.Length, actual.Length);
            foreach (var (left, right) in expected.Zip(actual))
            {
                Assert.Equal((left.Directory, left.File, left.State, left.Platform, left.Language, left.Version, left.Receipt?.GenerationId),
                    (right.Directory, right.File, right.State, right.Platform, right.Language, right.Version, right.Receipt?.GenerationId));
                Assert.Equal(left.MissingParts, right.MissingParts);
                Assert.Equal(left.ReceiptProtection, right.ReceiptProtection);
                Assert.Equal(left.CheckedDirectory, right.CheckedDirectory);
                Assert.Equal(left.CheckedParts?.OrderBy(pair => pair.Key), right.CheckedParts?.OrderBy(pair => pair.Key));
            }
        }
    }
}
