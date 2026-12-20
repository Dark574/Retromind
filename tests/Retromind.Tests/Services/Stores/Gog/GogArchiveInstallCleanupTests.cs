using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalInstallationAndCombinedArchiveOrderAreRetiredWithoutDeletion(bool combined)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous");
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = combined
            ? await fixture.Publish("11", "2", "replacement", [old], combinedInstallation: authorization.Operation)
            : await fixture.Publish("11", "2", "replacement", installedRevision: old.PackageRevision, installAuthorization: authorization);
        Assert.False(replacement.InstallCleanup!.Completed);
        var archiveJob = Completion(fixture.Settings, replacement, old);
        archiveJob = archiveJob with { ArchiveDownload = archiveJob.ArchiveDownload! with
        {
            CleanupInstallation = authorization.Operation
        } };
        var gameJob = new DownloadJob(authorization.Operation, "game-item", DownloadStore.Gog, DownloadKind.Update,
            replacement.PackageRevision, false, false, false, DownloadState.Completed, Platform: "windows",
            StoreGameId: "11", ArchiveTarget: authorization.Target, ArchiveInstallConsent: authorization.Consent);
        var store = new GogArchiveManifestStore();
        var before = await store.PreviewCleanupAsync(fixture.Settings);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(before, old).Reason);

        await store.RunCleanupAsync(fixture.Settings, combined ? [archiveJob, gameJob] : [gameJob], () => true);
        await store.RunCleanupAsync(fixture.Settings, [gameJob with
        {
            ArchiveInstallApplied = true, Reason = DownloadReason.SavePending
        }], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));

        var completed = gameJob with { ArchiveInstallApplied = true };
        Assert.Equal(GogArchiveCleanupRun.Finished, (await store.RunCompletionCleanupAsync(fixture.Settings,
            combined ? [archiveJob, completed] : [completed], [], () => true)).Status);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.Equal("replacement", File.ReadAllText(fixture.PartPath(replacement)));
        var after = await new GogArchiveManifestStore().PreviewCleanupAsync(fixture.Settings);
        Assert.False(Find(after, old).Previous.IsFullyRemoved);
        Assert.Null(Find(after, replacement).Previous.InstallCleanup);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings, [], () => true));
    }

    [Fact]
    public async Task AnOldConsentCannotAuthorizeANewPublicationAndAnExistingReceiptCannotGainConsent()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous");
        var beforeEnable = fixture.Settings.ProtectExistingInstallers();
        Assert.Null(GogArchiveInstallAuthorization.Capture(beforeEnable, Guid.NewGuid()));
        var obsolete = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid(), publicationBased: true)! with { Consent = Guid.NewGuid() };
        var replacement = await fixture.Publish("11", "2", "replacement", installedRevision: old.PackageRevision,
            installAuthorization: obsolete);
        Assert.Null(replacement.InstallCleanup);
        Assert.Null(replacement.CleanupConsent);

        var current = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid(), publicationBased: true)!;
        var republished = await fixture.Publish("11", "2", "replacement", installedRevision: old.PackageRevision,
            installAuthorization: current);
        Assert.Equal(replacement.GenerationId, republished.GenerationId);
        Assert.Null(republished.InstallCleanup);
        Assert.Null(republished.DownloadCompletion);
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        Assert.True(File.Exists(fixture.PartPath(old)));
    }

    [Fact]
    public async Task InstallationDoesNotApproveAnAdoptedOriginalAndCleanupRechecksTheReplacement()
    {
        using var fixture = new Fixture();
        var old = await fixture.AdoptInPlace();
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid(), publicationBased: true)!;
        var replacement = await fixture.Publish("11", "2", "replacement", platform: GogInstallPlatform.Linux,
            installAuthorization: authorization);
        Assert.Null(replacement.DownloadCompletion);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        File.WriteAllText(fixture.PartPath(replacement), "damaged");
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.Equal("damaged", File.ReadAllText(fixture.PartPath(replacement)));
    }

    [Theory]
    [InlineData("1.2", false)]
    [InlineData("1.3", false)]
    [InlineData("1.3.0", false)]
    [InlineData("1.4", true)]
    [InlineData("release-early-access", false)]
    public async Task APublicationRequiresAProvablyNewerVariant(string current, bool newer)
    {
        using var fixture = new Fixture();
        var previous = await fixture.Publish("11", "1.3", "previous");
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid(), publicationBased: true)!;
        var replacement = await fixture.Publish("11", current, "replacement", installAuthorization: authorization);
        Assert.Equal(newer, replacement.DownloadCompletion != null);
        Assert.Null(replacement.InstallCleanup);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.Equal(!newer, File.Exists(fixture.PartPath(previous)));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task ANewInstallationDoesNotChooseBetweenTwoDocumentedPotentialPredecessors()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.1", "previous");
        var other = await fixture.Publish("11", "1.2", "different previous", historicalReceipt: true);
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid(), publicationBased: true)!;
        var replacement = await fixture.Publish("11", "1.4", "replacement", installAuthorization: authorization);
        Assert.Null(replacement.InstallCleanup);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(other)));
    }
}
