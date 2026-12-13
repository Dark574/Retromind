using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameUpdateCleanupWaitsForDurableInstallationEvenWithACombinedArchiveOrder(bool combined)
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
        Assert.Equal(GogArchiveCleanupReason.AwaitingInstallation, Find(before, old).Reason);

        await store.RunCleanupAsync(fixture.Settings, combined ? [archiveJob, gameJob] : [gameJob], () => true);
        await store.RunCleanupAsync(fixture.Settings, [gameJob with
        {
            ArchiveInstallApplied = true, Reason = DownloadReason.SavePending
        }], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));

        // A restart reloads the durable job and receipt. There is only one recorded removal.
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings,
            combined ? [archiveJob, gameJob with { ArchiveInstallApplied = true }] : [gameJob with { ArchiveInstallApplied = true }],
            () => true));
        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.Equal("replacement", File.ReadAllText(fixture.PartPath(replacement)));
        var after = await new GogArchiveManifestStore().PreviewCleanupAsync(fixture.Settings);
        Assert.True(Find(after, old).Previous.IsFullyRemoved);
        Assert.Equal(authorization.Operation, Find(after, old).Previous.Cleanup!.JobId);
        Assert.True(Find(after, replacement).Previous.InstallCleanup!.Completed);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings, [], () => true));
    }

    [Fact]
    public async Task AnOldConsentCannotAuthorizeANewPublicationAndAnExistingReceiptCannotGainConsent()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous");
        var beforeEnable = fixture.Settings.ProtectExistingInstallers();
        Assert.Null(GogArchiveInstallAuthorization.Capture(beforeEnable, Guid.NewGuid()));
        var obsolete = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())! with { Consent = Guid.NewGuid() };
        var replacement = await fixture.Publish("11", "2", "replacement", installedRevision: old.PackageRevision,
            installAuthorization: obsolete);
        Assert.Null(replacement.InstallCleanup);
        Assert.Null(replacement.CleanupConsent);

        var current = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var republished = await fixture.Publish("11", "2", "replacement", installedRevision: old.PackageRevision,
            installAuthorization: current);
        Assert.Equal(replacement.GenerationId, republished.GenerationId);
        Assert.Null(republished.InstallCleanup);
        Assert.False(await fixture.Store.CompleteInstallCleanupAsync(fixture.Settings, current, "11", republished.PackageRevision));
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        Assert.True(File.Exists(fixture.PartPath(old)));
    }

    [Fact]
    public async Task InstallationDoesNotApproveAnAdoptedOriginalAndCleanupRechecksTheReplacement()
    {
        using var fixture = new Fixture();
        var old = await fixture.AdoptInPlace();
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = await fixture.Publish("11", "2", "replacement", platform: GogInstallPlatform.Linux,
            installedRevision: old.PackageRevision, installAuthorization: authorization);
        Assert.True(await fixture.Store.CompleteInstallCleanupAsync(fixture.Settings, authorization, "11", replacement.PackageRevision));
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        var candidate = Find(preview, old);
        Assert.Equal(GogArchiveCleanupReason.AdoptedConsentRequired, candidate.Reason);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.False(candidate.Previous.Cleanup!.OriginalApproved);

        File.WriteAllText(fixture.PartPath(replacement), "damaged");
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true,
            approvals: [new(old.GenerationId, replacement.GenerationId, authorization.Operation)]);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.Equal("damaged", File.ReadAllText(fixture.PartPath(replacement)));
    }

    [Theory]
    [InlineData("1.2", false)]
    [InlineData("1.3", false)]
    [InlineData("1.3.0", false)]
    [InlineData("1.4", true)]
    [InlineData("release-early-access", false)]
    public async Task ANewInstallationWithoutAnInstalledFingerprintRequiresAProvablyNewerVariant(string current, bool newer)
    {
        using var fixture = new Fixture();
        var previous = await fixture.Publish("11", "1.3", "previous");
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = await fixture.Publish("11", current, "replacement", installAuthorization: authorization);
        Assert.Equal(newer, replacement.InstallCleanup != null);
        Assert.Equal(newer, await fixture.Store.CompleteInstallCleanupAsync(fixture.Settings, authorization,
            "11", replacement.PackageRevision));
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.Equal(!newer, File.Exists(fixture.PartPath(previous)));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task ANewInstallationDoesNotChooseBetweenTwoDocumentedPotentialPredecessors()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.1", "previous");
        var other = await fixture.Publish("11", "1.2", "different previous");
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = await fixture.Publish("11", "1.4", "replacement", installAuthorization: authorization);
        Assert.Null(replacement.InstallCleanup);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(other)));
    }
}
