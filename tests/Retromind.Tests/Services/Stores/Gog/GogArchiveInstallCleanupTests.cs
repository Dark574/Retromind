using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{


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

        Assert.Null(replacement.CleanupConsent);

        var current = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var republished = await fixture.Publish("11", "2", "replacement", installedRevision: old.PackageRevision,
            installAuthorization: current);
        Assert.Equal(replacement.GenerationId, republished.GenerationId);

        Assert.Null(republished.Replacement?.Operation);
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
            installAuthorization: authorization);
        Assert.Null(replacement.Replacement?.Operation);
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
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = await fixture.Publish("11", current, "replacement", installAuthorization: authorization);
        Assert.Equal(newer, replacement.Replacement?.Operation != null);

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
        EditReceipt(fixture, other, json => json.AsObject().Remove("replacement"));
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = await fixture.Publish("11", "1.4", "replacement", installAuthorization: authorization);

        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(other)));
    }
}
