using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;
using static Retromind.ViewModels.DesktopGogWorkflow;
using static Retromind.ViewModels.GogInstallDialogViewModel;

namespace Retromind.Tests.ViewModels;

public sealed class GogInstallPreparationTests
{
    private static readonly QueuedGogPayload Linux = new(GogInstallPlatform.Linux, "revision", "payload");
    private static readonly GogPreparedInstallComponent Game = new("123", "linux", "revision", "payload");
    private static readonly GogPreparedInstallPlan Family = new(2, Game,
        [new("501", "linux", "revision", "payload", State: GogInstallComponentState.Retained)], "scope", "target");

    [Theory]
    [InlineData("linux", GogInstallPlatform.Linux)]
    [InlineData("windows", GogInstallPlatform.Windows)]
    public void PreparedPlatformWorksOfflineAndStillHonoursTheQueueFilter(string platform, GogInstallPlatform expected)
    {
        var plan = new GogPreparedInstallPlan(1, Game with { Platform = platform });
        var preparation = new GogInstallPreparation(GogInstallOperation.Install, null, plan);
        Assert.Equal([expected], preparation.Platforms(null));
        Assert.Equal([expected], preparation.Platforms([GogInstallPlatform.Linux, GogInstallPlatform.Windows]));
        var other = expected == GogInstallPlatform.Windows ? GogInstallPlatform.Linux : GogInstallPlatform.Windows;
        var mismatch = new GogInstallPreparation(GogInstallOperation.Install, Linux with { Platform = other }, plan);
        Assert.Empty(mismatch.Platforms(null)!);
    }

    [Fact]
    public void UnpreparedPayloadFiltersOnlinePlatformsAndRequiresAnArchiveLookup()
    {
        var preparation = new GogInstallPreparation(GogInstallOperation.Install, Linux, null);
        Assert.Null(preparation.Platforms(null));
        Assert.Equal([GogInstallPlatform.Linux], preparation.Platforms([GogInstallPlatform.Windows, GogInstallPlatform.Linux]));
        Assert.Same(Linux, preparation.ArchiveLookup);
        var options = preparation.Options(new(), queuedInstallerFound: true);
        Assert.True(options.HasArchivedInstaller);
        Assert.False(options.OfferArchiveSetup);
        Assert.False(options.CleanInstall);
        Assert.Null(options.CanArchiveInstallers);
    }

    [Theory]
    [InlineData("Install", false, false, true)]
    [InlineData("Reinstall", true, false, false)]
    [InlineData("Update", true, true, false)]
    public void UnpreparedOperationsKeepDialogDefaults(string name, bool reapply, bool update, bool setup)
    {
        var preparation = new GogInstallPreparation(Enum.Parse<GogInstallOperation>(name), null, null);
        var options = preparation.Options(new(), false);
        Assert.Equal(reapply, preparation.ReapplyInstalledDlcs);
        Assert.Equal(update, options.IsUpdate);
        Assert.Equal(setup, options.OfferArchiveSetup);
        Assert.Null(options.CleanInstall);
        Assert.False(options.AllowCleanUpdate);
        Assert.Null(preparation.ArchiveLookup);
    }

    [Theory]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(false, true, false, true, true)]
    [InlineData(false, false, null, null, false)]
    public void PreparedRetentionAndArchiveAvailabilityAreIndependent(bool disabled, bool keepByDefault,
        bool? planKeep, bool? canArchive, bool archived)
    {
        var game = archived ? Game with { Archive = new("id", "generation", "binding", "directory") } : Game;
        var preparation = new GogInstallPreparation(GogInstallOperation.Install, Linux,
            new(1, game, KeepArchive: planKeep));
        var options = preparation.Options(new() { GameArchiveDisabled = disabled, KeepGogInstallers = keepByDefault }, false);
        Assert.Null(preparation.ArchiveLookup);
        Assert.Equal(archived, options.HasArchivedInstaller);
        Assert.Equal(!archived, options.OfferArchiveSetup);
        Assert.Equal(canArchive, options.CanArchiveInstallers);
        Assert.Equal(planKeep ?? keepByDefault, options.KeepOfflineInstallers);
    }

    [Fact]
    public void ArchiveConfiguredInTheDialogSuppliesTheDirectGrantAndOneTimeChoice()
    {
        var preparation = new GogInstallPreparation(GogInstallOperation.Install, null, null);
        var disabled = preparation.Options(new() { GameArchiveDisabled = true }, false);
        Assert.True(disabled.OfferArchiveSetup);
        Assert.False(disabled.CanArchiveInstallers);
        var configured = ArchiveSettings();
        Assert.True(preparation.Options(configured, false).CanArchiveInstallers);
        var direct = Guid.NewGuid();
        var selection = preparation.Confirm(Request() with { KeepOfflineInstallers = true }, configured,
            [], direct, queuedAuthorization: null);
        Assert.Equal(configured with { KeepGogInstallers = true }, selection.Settings);
        Assert.Equal(direct, selection.Authorization?.Operation);
        Assert.Equal(configured.GogCleanupConsent, selection.Authorization?.Consent);
        Assert.False(configured.KeepGogInstallers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairWithoutPayloadUsesOnlyTheQueuedGrant(bool authorized)
    {
        var preparation = new GogInstallPreparation(GogInstallOperation.Reinstall, null, null);
        var settings = ArchiveSettings();
        var grant = authorized ? GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid()) : null;
        var selection = preparation.Confirm(Request(), settings, [], directOperation: null, queuedAuthorization: grant);
        Assert.Null(preparation.Options(settings, false).CleanInstall);
        Assert.Equal(authorized, selection.Authorization != null);
        Assert.Same(grant, selection.Authorization);
    }

    [Theory]
    [InlineData("Reinstall", true, "b,A")]
    [InlineData("Reinstall", false, "b,a,A")]
    [InlineData("Update", false, "b,a,A")]
    public void OnlyCleanReinstallFiltersSelectedIdsInOriginalOrder(string operation, bool clean, string expected)
    {
        var preparation = new GogInstallPreparation(Enum.Parse<GogInstallOperation>(operation), null, null);
        GogDlcInstallationState[] installed = [new() { ProductId = " b " }, new() { ProductId = "a" }, new() { ProductId = "A" }];
        var request = Request() with { CleanInstall = clean, DlcProductIdsToReinstall = ["A", "b"] };
        var selection = preparation.Confirm(request, new(), installed, Guid.NewGuid(), null);
        Assert.Equal(expected.Split(','), selection.Dlcs.Select(dlc => dlc.ProductId.Trim()));
        Assert.Same(installed, preparation.Confirm(request with { DlcProductIdsToReinstall = null },
            new(), installed, Guid.NewGuid(), null).Dlcs);
    }

    [Fact]
    public void FamilyRequiresFreshScopeTargetAndPathAndCannotCleanARetainedDlc()
    {
        var preparation = new GogInstallPreparation(GogInstallOperation.Update, Linux, Family);
        var options = preparation.Options(new(), false);
        Assert.True(options.AllowCleanUpdate);
        Assert.False(options.CleanInstall);
        Assert.True(preparation.MatchesScope(new("scope", "target", [])));
        Assert.False(preparation.MatchesScope(new("changed", "target", [])));
        Assert.False(preparation.MatchesScope(new("scope", "changed", [])));
        Assert.True(preparation.AcceptsTarget("/games/title", Request()));
        Assert.False(preparation.AcceptsTarget("/other", Request()));
        Assert.Equal(OperatingSystem.IsWindows(), preparation.AcceptsTarget("/games/Title", Request()));
        Assert.False(preparation.AcceptsTarget("/games/title", Request() with { CleanInstall = true }));
    }

    [Fact]
    public void CleanFamilyReinstallKeepsAllDialogProductsEvenAfterClearSelection()
    {
        var plan = Family with { Clean = true, Dlcs = [Game with { Product = "501" }] };
        var preparation = new GogInstallPreparation(GogInstallOperation.Reinstall, Linux, plan);
        var options = preparation.Options(new(), false);
        var dialog = new GogInstallDialogViewModel("Fixture", "/games/title", [], preparation.Platforms(null),
            isUpdate: options.IsUpdate, installedDlcsToReinstall: [new() { ProductId = "501" }],
            allowCleanUpdate: options.AllowCleanUpdate) { CleanInstall = options.CleanInstall!.Value };
        Assert.True(dialog.CleanInstall);
        Assert.False(dialog.ShowDlcReinstallSelection);
        dialog.ClearInstalledDlcSelectionCommand.Execute(null);
        dialog.ConfirmCommand.Execute(null);
        Assert.NotNull(dialog.Result);
        Assert.Equal(["501"], dialog.Result.DlcProductIdsToReinstall);
        Assert.True(preparation.AcceptsTarget("/games/title", dialog.Result));
    }

    private static GogInstallDialogResult Request() => new("/games/title", GogInstallPlatform.Linux,
        null, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false);

    private static DownloadSettings ArchiveSettings()
    {
        var id = Guid.NewGuid().ToString("N");
        return new DownloadSettings { GameArchiveRoot = "Archive", GogArchiveIdentity = $"v1:{id}:0" }
            .AllowFutureCleanup(id, null, "fixture");
    }
}
