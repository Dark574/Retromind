using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveInstallerSetTests
{
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task AssignedSetStaysOneCandidateAndShowsIncompleteNumbering(int partNumber, bool missing)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Base Game", []);
        const string main = "setup_base_1_(11939).exe";
        var files = new List<string> { main };
        if (partNumber != 0)
            files.Add($"setup_base_1_(11939)-{partNumber}.bin");
        foreach (var file in files)
            root.CreateFile("archive/Box/" + file, "installer");
        var reference = new GogArchiveInstallerReference("Box", main);
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Base Game", "Box", InstallerSets: [reference]));
        var service = new LibraryHealthService(root.RootPath, root.GetPath("Library"));

        using var monitor = new GogArchiveManifestTests.OpenMonitor(files.Select(name => root.GetPath("archive", "Box", name)).ToArray());
        var health = await service.ScanAsync([], downloadSettings: setup.Settings);
        var finding = Assert.Single(health.Archive!.Findings);
        Assert.Equal(GogArchiveLocalFindingKind.InstallerCandidate, finding.Kind);
        Assert.Equal("11", finding.Assignment!.ProductId);
        Assert.False(finding.NeedsAssignment);
        Assert.True(finding.Installer!.HasExplicitBinding);
        Assert.Equal(missing, finding.Installer.HasNumberingGap);
        Assert.Equal(files.Select(file => "Box/" + file), finding.Installer.Parts);
        Assert.Contains(GogArchiveStrings.Get("Local.AssignedInstallerWithoutReceipt", "Assigned installer set without a package receipt"),
            GogArchiveStrings.LocalFinding(finding));

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var row = Assert.Single(preview.Rows);
        Assert.Equal(GogArchiveImportStatus.Confirmed, row.Status);
        Assert.Equal(files, row.Installer!.Files);
        Assert.Equal(missing, row.Installer.HasNumberingGap);

        var pending = await api.Inventory.FindPendingVerificationAsync(setup.Store, setup.Settings, preview.Manifest, "11", default);
        Assert.Equal(reference, Assert.Single(pending.Sets));
        Assert.False(monitor.HasActivity());
    }

    [Theory]
    [InlineData("setup_competing-1.exe")]
    [InlineData("setup_competing.sh")]
    public async Task CompetingEntryPointsLeavePartUnassigned(string alternate)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        api.AddProduct("11", "Base 11", []);
        api.AddProduct("12", "Base 12", []);
        const string main = "setup_competing.exe";
        const string part = "setup_competing-1.bin";
        foreach (var file in new[] { main, alternate, part })
            root.CreateFile("archive/Box/" + file, "fixture");
        var setup = await Prepare(root, api,
            new("11", "Base 11", "Box", InstallerSets: [new("Box", main)]),
            new("12", "Base 12", "Box", InstallerSets: [new("Box", alternate)]));

        var check = setup.Store.CheckLocalInventory(setup.Settings, default);
        Assert.Equal(3, check.Findings.Count);
        var extra = Assert.Single(check.Findings, row => row.Path.EndsWith(part, StringComparison.Ordinal));
        Assert.True(extra.NeedsAssignment);
        Assert.Null(extra.Assignment);
        Assert.True(extra.Installer!.AdditionalPart);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Assert.All(preview.Rows, row => Assert.Single(row.Installer!.Files));
        var orphan = Assert.Single(preview.Rows, row => row.Installer!.Reference.FileName == part);
        Assert.Equal(GogArchiveImportReason.AdditionalInstallerPart, orphan.Reason);
        Assert.True(GogArchiveManifestStore.CanIgnoreImportRow(orphan));
    }

    [Fact]
    public async Task EachVersionAndDlcKeepsItsOwnPartListInASharedFolder()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11"]);
        api.AddProduct("11", "Base", ["12"]);
        api.AddProduct("12", "DLC", []);
        var sets = new[] { "setup_base_1.2_en", "setup_base_1.3_de", "setup_base_dlc_1.3_en" };
        foreach (var name in sets)
        {
            root.CreateFile($"archive/Box/{name}.exe", "installer");
            root.CreateFile($"archive/Box/{name}-1.bin", "part");
        }
        var setup = await Prepare(root, api,
            new("11", "Base", "Box", InstallerSets: [new("Box", sets[0] + ".exe"), new("Box", sets[1] + ".exe")]),
            new("12", "DLC", "Box", "11", [new("Box", sets[2] + ".exe")]));

        var check = setup.Store.CheckLocalInventory(setup.Settings, default);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Assert.Equal(3, check.Findings.Count);
        Assert.Equal(3, preview.Rows.Count);
        for (var index = 0; index < sets.Length; index++)
        {
            var name = sets[index];
            var expected = index == 2 ? "12" : "11";
            var candidate = Assert.Single(check.Findings, finding => finding.Path == $"Box/{name}.exe");
            Assert.Equal(expected, candidate.Assignment!.ProductId);
            Assert.Equal(new[] { $"Box/{name}.exe", $"Box/{name}-1.bin" }, candidate.Installer!.Parts);
            var row = Assert.Single(preview.Rows, row => row.Installer!.Reference.FileName == name + ".exe");
            Assert.Equal(expected, Assert.Single(row.Products).Id);
            Assert.Equal(new[] { name + ".exe", name + "-1.bin" }, row.Installer!.Files);
        }
    }

    [Fact]
    public async Task CanIndependentlyIgnoreAnAddedPatchPartAndRestoreTheWholeSet()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["1207658719"], ["1207658719"]);
        api.AddProduct("1207658719", "SpellForce Platinum", []);
        const string dir = "SpellForce I Platinum";
        const string main = "setup_spellforce_-_platinum_edition_1.54.75000_(17748).exe";
        const string patch = "SpellforcePE_GerPatchV3.exe";
        const string part = "SpellforcePE_GerPatchV3-1.bin";
        const string lone = "userdata.bin";
        root.CreateFile($"archive/{dir}/{main}", "main");
        root.CreateFile($"archive/{dir}/{patch}", "patch");
        var setup = await Prepare(root, api,
            new GogArchiveAssignment("1207658719", "SpellForce Platinum", dir, InstallerSets: [new(dir, main)]));
        var initial = await Preview();
        var patchRef = new GogArchiveInstallerReference(dir, patch);
        var firstIgnore = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, initial.Manifest, [patchRef], false, initial, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, firstIgnore.Status);
        Assert.Equal(new[] { patch }, Assert.Single(firstIgnore.Snapshot!.IgnoredImports).Files);
        root.CreateFile($"archive/{dir}/{part}", "added after ignore");
        root.CreateFile($"archive/{dir}/{lone}", "unrelated");

        var withPart = await Preview();
        Assert.Equal(new[] { patch }, Assert.Single(withPart.Manifest.IgnoredImports).Files);
        Assert.DoesNotContain(withPart.Rows, row => row.Installer?.Reference == patchRef);
        var partRow = Assert.Single(withPart.Rows, row => row.Installer?.Reference.FileName == part);
        Assert.Equal(GogArchiveImportReason.AdditionalInstallerPart, partRow.Reason);
        Assert.Equal(new[] { part }, partRow.Installer!.Files);
        Assert.True(GogArchiveManifestStore.CanIgnoreImportRow(partRow));
        Assert.Equal(GogArchiveImportReason.AdditionalInstallerPart, Assert.Single(withPart.Rows, row =>
            row.Installer?.Reference.FileName == lone).Reason);
        Assert.Contains(Check(), row => row.Path.EndsWith(part, StringComparison.Ordinal) && row.NeedsAssignment);

        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SetLocalArchiveCheck(setup.Store.CheckLocalInventory(setup.Settings, default));
        Assert.Equal(1, model.AffectedArchiveProducts);
        Assert.Equal(2, model.UnassignedInstallerCount);
        Assert.DoesNotContain(model.SelectedLocalFindings, row => row.Path.EndsWith(part, StringComparison.Ordinal));
        model.ImportFilter = model.ImportFilters.Single(option => option.Key == nameof(GogArchiveImportStatus.Confirmed));
        model.SelectedArchiveFinding = Assert.Single(model.UnassignedArchiveFindings, row => row.Path.EndsWith(part, StringComparison.Ordinal));
        model.ReviewArchiveFinding.Execute(null);
        await model.FindImportSuggestions.ExecuteAsync(null);
        var local = Assert.Single(model.ImportRows, row => row.LocalFileName == part);
        Assert.Same(local, model.SelectedImportRow);
        Assert.True(model.OpenImportPicker.CanExecute(null));
        Assert.True(local.CanIgnore);

        var secondIgnore = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, withPart.Manifest,
            [partRow.Installer.Reference], false, withPart, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, secondIgnore.Status);
        Assert.DoesNotContain(Check(), row => row.Path.EndsWith(part, StringComparison.Ordinal));
        Assert.Contains(Check(), row => row.Path.EndsWith(lone, StringComparison.Ordinal));
        var restored = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, secondIgnore.Snapshot!,
            [patchRef, partRow.Installer.Reference], true, null, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, restored.Status);
        var whole = await Preview();
        var wholePatch = Assert.Single(whole.Rows, row => row.Installer?.Reference == patchRef);
        Assert.Equal(new[] { patch, part }, wholePatch.Installer!.Files);
        Assert.True(GogArchiveManifestStore.CanIgnoreImportRow(wholePatch));
        var wholeIgnore = await setup.Store.ChangeImportIgnoresAsync(setup.Settings, whole.Manifest, [patchRef], false, whole, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, wholeIgnore.Status);
        Assert.Equal(new[] { patch, part }, Assert.Single(wholeIgnore.Snapshot!.IgnoredImports).Files);
        Assert.DoesNotContain(Check(), row => row.Path.EndsWith(part, StringComparison.Ordinal));
        Assert.Contains(Check(), row => row.Path.EndsWith(lone, StringComparison.Ordinal));

        Task<GogArchiveImportPreview> Preview() => api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        IReadOnlyList<GogArchiveLocalFinding> Check() => setup.Store.CheckLocalInventory(setup.Settings, default).Findings;
    }


}
