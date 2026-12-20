using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task PrivateMount_LocalArchiveFamilyAcceptsTheConfirmedRemountAndRejectsAnotherMedium()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        const string script = "#!/bin/sh\nexit 0\n";
        var old = await fixture.Publish("11", "1.0", script, platform: GogInstallPlatform.Linux, installerFileName: "base.sh");
        var addon = await fixture.Publish("12", "1.0", script, platform: GogInstallPlatform.Linux, parent: "11");
        var file = ReceiptPath(fixture, old);
        var json = JsonNode.Parse(File.ReadAllBytes(file))!.AsObject();
        json["schemaVersion"] = GogArchivePackageReceipt.CurrentSchema;
        json["files"]![0]!["fileIdentity"]!["mode"] = null;
        File.WriteAllText(file, json.ToJsonString());
        old = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts, item => item.Assignment.ProductId == "11");
        Assert.Equal(GogArchivePackageReceipt.CurrentSchema, old.SchemaVersion);
        Assert.Equal(GogArchivePackageReceipt.CurrentSchema, addon.SchemaVersion);
        var plan = new GogPreparedInstallPlan(2, GogArchiveManifestStore.CaptureLocalArchiveComponent(old, "Game", "1.0"),
            [GogArchiveManifestStore.CaptureLocalArchiveComponent(addon, "DLC", "1.0")]);
        var components = plan.Components.ToArray();
        RemountWithSpare(fixture);
        using (var sources = await fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, components, default))
        {
            sources.Verify();
            Assert.NotEqual(old.Files[0].FileIdentity.Identity.MountId, sources["11"].Source.Stamp.Identity.MountId);
        }
        fixture.Unmount();
        var missing = await Assert.ThrowsAsync<GogArchiveVolumeException>(() =>
            fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, components, default));
        Assert.Equal(Retromind.Services.Downloads.DownloadReason.ArchiveVolumeMissing, missing.Reason);
        var foreign = fixture.Root.CreateDirectory("Foreign");
        GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, fixture.Archive);
        try
        {
            var different = await Assert.ThrowsAsync<GogArchiveVolumeException>(() =>
                fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, components, default));
            Assert.Equal(Retromind.Services.Downloads.DownloadReason.ArchiveVolumeDifferent, different.Reason);
            Assert.Empty(Directory.GetFiles(foreign, "*", SearchOption.AllDirectories));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", fixture.Archive); }
    }











    private static void RemountWithSpare(Fixture fixture)
    {
        var before = LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value.MountId;
        fixture.Unmount();
        var spacer = fixture.Root.CreateDirectory("spare-mount");
        GogArchiveManifestTests.MountCommand("mount", "--bind", spacer, spacer);
        try { fixture.Remount(); }
        finally { GogArchiveManifestTests.MountCommand("umount", spacer); }
        Assert.NotEqual(before, LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value.MountId);
    }

}
