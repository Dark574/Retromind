using Retromind.Resources;
using Retromind.Helpers;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;
using System.Security.Cryptography;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private const string Stellaris = "1508702879";
    private const string StellarisOriginal = "stellaris_4_6_1_95698.sh";
    private static readonly (string Id, string Title, string File)[] StellarisDlcs =
    [
        ("1122806862", "Leviathans Story Pack", "stellaris_leviathans_story_pack_4_6_1_95698.sh"),
        ("1161571108", "BioGenesis", "stellaris_biogenesis_4_6_1_95698.sh"),
        ("1197675719", "Grand Archive", "stellaris_grand_archive_4_6_1_95698.sh"),
        ("1201080038", "Day 1 Unlock: Rick The Cube Species Portrait", "stellaris_rick_the_cube_species_portrait_4_6_1_95698.sh"),
        ("1209094315", "Distant Stars Story Pack", "stellaris_distant_stars_story_pack_4_6_1_95698.sh"),
        ("1210745577", "First Contact Story Pack", "stellaris_first_contact_story_pack_4_6_1_95698.sh"),
        ("1224617462", "Vipra the Vapor Species Portrait", "stellaris_vipra_the_vapor_species_portrait_4_6_1_95698.sh"),
        ("1253915653", "Aquatics Species Pack", "stellaris_aquatics_species_pack_4_6_1_95698.sh"),
        ("1316465607", "MegaCorp", "stellaris_megacorp_4_6_1_95698.sh"),
        ("1404109174", "Shadows of the Shroud", "stellaris_shadows_of_the_shroud_4_6_1_95698.sh"),
        ("1414149508", "Toxoids Species Pack", "stellaris_toxoids_species_pack_4_6_1_95698.sh"),
        ("1420212493", "Lithoids Species Pack", "stellaris_lithoids_species_pack_4_6_1_95698.sh"),
        ("1488827509", "Nemesis", "stellaris_nemesis_4_6_1_95698.sh"),
        ("1490429179", "Horizon Signal", "stellaris_horizon_signal_4_6_1_95698.sh"),
        ("1554166669", "Cosmic Storms", "stellaris_cosmic_storms_4_6_1_95698.sh"),
        ("1558204482", "Astral Planes", "stellaris_astral_planes_4_6_1_95698.sh"),
        ("1619776270", "Anniversary Portraits", "stellaris_anniversary_portraits_4_6_1_95698.sh"),
        ("1719728208", "Stargazer Species Portrait", "stellaris_stargazer_species_portrait_4_6_1_95698.sh"),
        ("1775099226", "The Machine Age", "stellaris_the_machine_age_4_6_1_95698.sh"),
        ("1790030450", "Federations", "stellaris_federations_4_6_1_95698.sh"),
        ("1839971018", "Infernals Species Pack", "stellaris_infernals_species_pack_4_6_1_95698.sh"),
        ("1863527056", "Overlord", "stellaris_overlord_4_6_1_95698.sh"),
        ("1897107160", "Arachnoid Portrait Pack", "stellaris_arachnoid_portrait_pack_4_6_1_95698.sh"),
        ("1988097366", "Apocalypse", "stellaris_apocalypse_4_6_1_95698.sh"),
        ("1999794856", "Plantoids Species Pack", "stellaris_plantoids_species_pack_4_6_1_95698.sh"),
        ("2048809075", "Galactic Paragons", "stellaris_galactic_paragons_4_6_1_95698.sh"),
        ("2071004157", "Nomads", "stellaris_nomads_4_6_1_95698.sh"),
        ("2085251567", "Willpower", "stellaris_willpower_4_6_1_95698.sh"),
        ("2106739867", "Ancient Relics Story Pack", "stellaris_ancient_relics_4_6_1_95698.sh"),
        ("2112845659", "Necroids Species Pack", "stellaris_necroids_species_pack_4_6_1_95698.sh")
    ];

    [Fact]
    public async Task StellarisFamilyApprovalWorksOfflineAndRetainsEachOriginalUntilItsOwnReplacement()
    {
        using var f = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var all = await SaveStellarisFamily(f, includeOtherVariants: true);
        var original = all[Stellaris];
        var leviathans = StellarisDlcs[0];
        var biogenesis = StellarisDlcs[1];
        var grandArchive = StellarisDlcs[2];
        var distantStars = StellarisDlcs[4];
        var mod = "stellaris_mod_4_6_1_95698.sh";
        var windows = "setup_stellaris_leviathans_story_pack.exe";
        var otherBase = "stellaris_archived_by_user.sh";
        var unrelated = f.Root.CreateFile("Archive/Stellaris/user-owned-mod.tar.gz", "foreign file");
        var sets = await f.Store.ReadOriginalsAsync(f.Settings);
        GogOriginalSet Set(string id) => sets.Single(set => set.Key.ProductId == id &&
            Path.GetFileName(all[id]) == set.Key.Installer.FileName);
        var unproven = new GogOriginalVariant(GogInstallPlatform.Linux, null, null);
        await f.Store.SaveOriginalsAsync(f.Settings,
        [
            new(Set(leviathans.Id), GogOriginalDecisionKind.Approved, unproven),
            new(Set(biogenesis.Id), GogOriginalDecisionKind.Excluded),
            new(Set(grandArchive.Id), GogOriginalDecisionKind.Revoked)
        ]);
        var decisions = (await f.Store.ReadOriginalsAsync(f.Settings)).Where(set => set.Decision != null)
            .ToDictionary(set => set.Key, set => set.Decision);
        var previousOrder = GogArchiveManifestStore.CaptureOriginalScope(f.Settings, Guid.NewGuid(), [Stellaris]);
        var oldReplacement = await f.Publish(Stellaris, "4.6.2", "previous download", platform: GogInstallPlatform.Linux,
            installerFileName: "stellaris_4_6_2_95891.sh");
        string? confirmation = null;
        var confirmations = 0;
        var skipPaths = new[] { all[leviathans.Id], all[biogenesis.Id], all[grandArchive.Id], unrelated,
            f.Root.GetPath("Archive", "Stellaris", mod), f.Root.GetPath("Archive", "Stellaris", windows),
            f.Root.GetPath("Archive", "Stellaris", otherBase), f.PartPath(oldReplacement) };
        using (var watch = new GogArchiveManifestTests.OpenMonitor(skipPaths))
        {
            using var model = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
                prompt => { confirmation = prompt; confirmations++; return Task.FromResult(true); }, f.Store);
            await model.LoadAssignments.ExecuteAsync(null);
            model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(r => r.Name == StellarisOriginal);
            Assert.Equal(unproven, model.SelectedOriginalApproval!.Restriction);
            Assert.Equal(oldReplacement.GenerationId, model.SelectedOriginalApproval.Replacement?.GenerationId);
            Assert.True(model.ApproveOriginalFamily.CanExecute(null));
            await model.ApproveOriginalFamily.ExecuteAsync(null);

            Assert.Equal(1, confirmations);
            var size = $"{all.Where(pair => !skipPaths.Contains(pair.Value)).Sum(pair => new FileInfo(pair.Value).Length)} B";
            Assert.StartsWith(string.Format(GogArchiveStrings.Get("Original.ConfirmFamily", "{0} installer sets · {1}"), 28, size), confirmation);
            Assert.Contains(StellarisOriginal, confirmation);
            Assert.Contains(distantStars.File, confirmation);
            foreach (var skipped in skipPaths)
                Assert.DoesNotContain(Path.GetFileName(skipped), confirmation);
            Assert.Contains(string.Format(GogArchiveStrings.Get("Original.FamilySaved", "{0} installer sets approved."), 28), model.ApprovalMessage);
            Assert.Contains(string.Format(GogArchiveStrings.Get("Original.FamilySkipped", "{0} installer sets skipped"), 5), model.ApprovalMessage);
            Assert.All(skipPaths.Take(3), path => Assert.Contains(Path.GetFileName(path), model.ApprovalMessage));
            Assert.Contains(mod, model.ApprovalMessage);
            Assert.Contains(windows, model.ApprovalMessage);
            Assert.False(model.CanApproveOriginalFamily);
            Assert.Empty(api.RequestPaths);
            Assert.False(watch.HasActivity());
        }

        Assert.All(all.Values.Concat(skipPaths), path => Assert.True(File.Exists(path)));
        var restartedStore = new GogArchiveManifestStore();
        var saved = await restartedStore.ReadOriginalsAsync(f.Settings);
        Assert.Equal(29, saved.Count(set => set.Approved));
        Assert.All(saved.Where(set => set.Approved), set =>
        {
            Assert.Equal(unproven, set.Decision!.Variant);
            Assert.NotNull(Assert.Single(set.Decision.LocalParts).Sha256);
        });
        foreach (var set in saved.Where(set => decisions.ContainsKey(set.Key)))
            Assert.Equal(decisions[set.Key]!.Revision, set.Decision!.Revision);
        Assert.Null(saved.Single(set => set.Key.Installer.FileName == otherBase).Decision);
        Assert.Null(previousOrder!.For(Stellaris, unproven with { Language = "en", Group = "linux" }));
        Assert.Null(oldReplacement.OriginalPublication);

        // A later order captures each separately approved product, with the original platform pinned.
        var scope = GogArchiveManifestStore.CaptureOriginalScope(f.Settings, Guid.NewGuid(), [Stellaris])!;
        Assert.Null(scope.For(Stellaris, new(GogInstallPlatform.Windows, "en", "linux")));
        Assert.Null(scope.For(Stellaris, new(GogInstallPlatform.Linux, "en", null)));
        var concrete = new GogOriginalVariant(GogInstallPlatform.Linux, "fr", "linux");
        var baseScope = scope.For(Stellaris, concrete)!;
        var dlcScope = scope.For(distantStars.Id, concrete)!;
        var replacement = await f.Publish(Stellaris, "4.6.3", "new base", platform: concrete.Platform,
            language: concrete.Language!, group: concrete.Group!, originalOrder: baseScope);
        var dlc = await f.Publish(distantStars.Id, "4.6.3", "new DLC", platform: concrete.Platform,
            language: concrete.Language!, group: concrete.Group!, parent: Stellaris,
            installerFileName: "stellaris_distant_stars_story_pack_4_6_3_96800.sh", originalOrder: dlcScope);
        await restartedStore.RunCleanupAsync(f.Settings, [ArchiveProof(f, replacement, baseScope)], () => true);
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(all[distantStars.Id]));
        await restartedStore.RunCleanupAsync(f.Settings, [ArchiveProof(f, dlc, dlcScope)], () => true);
        Assert.False(File.Exists(all[distantStars.Id]));
        Assert.All(all.Where(pair => pair.Key != Stellaris && pair.Key != distantStars.Id), pair => Assert.True(File.Exists(pair.Value)));
        Assert.All(skipPaths.Append(f.PartPath(replacement)).Append(f.PartPath(dlc)), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task FamilyApprovalPreservesProviderLanguagesAndGroupsAndSkipsKnownConflicts()
    {
        using var f = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        const string group = "installer_linux_en";
        const string alternateGroup = "installer_linux_en_alternate";
        const string alternateLanguageGroup = "installer_linux_de";
        var partial = StellarisDlcs[2];
        var changedGroup = StellarisDlcs[1];
        var changedLanguage = StellarisDlcs[0];
        var files = new List<string>();
        await AddVerified(Stellaris, "Stellaris", StellarisOriginal, "en", group);
        await AddVerified(changedLanguage.Id, changedLanguage.Title, changedLanguage.File, "de", alternateLanguageGroup);
        await AddVerified(changedGroup.Id, changedGroup.Title, changedGroup.File, "en", alternateGroup);
        await AddVerified(partial.Id, partial.Title, partial.File, "en", null);

        using var watch = new GogArchiveManifestTests.OpenMonitor(files);
        string? confirmation = null;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            prompt => { confirmation = prompt; return Task.FromResult(true); }, f.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(r => r.Name == StellarisOriginal);
        Assert.True(model.CanApproveOriginalFamily);
        await model.ApproveOriginalFamily.ExecuteAsync(null);

        Assert.Contains(StellarisOriginal, confirmation);
        Assert.Contains(partial.File, confirmation);
        Assert.DoesNotContain(changedLanguage.File, confirmation);
        Assert.DoesNotContain(changedGroup.File, confirmation);
        Assert.Contains(changedLanguage.File, model.ApprovalMessage);
        Assert.Contains(changedGroup.File, model.ApprovalMessage);
        Assert.Contains(GogArchiveStrings.OriginalDifferentVariant, model.ApprovalMessage);
        Assert.Empty(api.RequestPaths);
        Assert.False(watch.HasActivity());

        var originals = (await f.Store.ReadOriginalsAsync(f.Settings)).ToDictionary(set => set.Key.ProductId);
        var exact = new GogOriginalVariant(GogInstallPlatform.Linux, "en", group);
        Assert.Equal(exact, originals[Stellaris].Decision!.Variant);
        Assert.Equal(exact with { Group = null }, originals[partial.Id].Decision!.Variant);
        Assert.Null(originals[changedLanguage.Id].Decision);
        Assert.Null(originals[changedGroup.Id].Decision);
        var scope = GogArchiveManifestStore.CaptureOriginalScope(f.Settings, Guid.NewGuid(), [Stellaris])!;
        Assert.Null(scope.For(partial.Id, exact with { Language = "de" }));
        Assert.NotNull(scope.For(partial.Id, exact with { Group = alternateGroup }));
        Assert.Null(scope.For(Stellaris, exact with { Group = alternateGroup }));

        async Task AddVerified(string id, string title, string name, string language, string? groupId)
        {
            const string folder = "Stellaris";
            var path = f.Root.CreateFile("Archive/" + folder + "/" + name, id);
            files.Add(path);
            var assignment = new GogArchiveAssignment(id, title, folder, id == Stellaris ? null : Stellaris,
                InstallerSets: [new(folder, name)]);
            var saved = await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings), assignment);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
            var bytes = File.ReadAllBytes(path);
            var directory = Path.GetDirectoryName(path)!;
            using var dir = new LinuxFileSystemHelper.DirectoryHandle(directory, LinuxFileSystemHelper.ReadEntryIdentity(directory)!.Value);
            var result = new GogArchivePackageResult(new(id, title, assignment.BaseProductId),
                new(GogInstallPlatform.Linux, language, groupId, "version",
                    [new(null, name, bytes.Length, Convert.ToHexString(MD5.HashData(bytes)))]),
                GogArchiveEvidence.Current, [new(name, GogArchivePartStatus.Verified,
                    Convert.ToHexString(SHA256.HashData(bytes)), dir.ObserveFile(name))]);
            Assert.Equal(GogArchiveAdoptionStatus.Saved,
                f.Store.PublishPackage(f.Settings, saved.Snapshot!, assignment, folder, dir.Identity, result, () => true, default).Status);
        }
    }

    private static async Task<Dictionary<string, string>> SaveStellarisFamily(Fixture f, bool includeOtherVariants)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await Add(Stellaris, "Stellaris", StellarisOriginal, includeOtherVariants ? ["stellaris_archived_by_user.sh"] : []);
        foreach (var (id, name, file) in StellarisDlcs)
        {
            var extras = includeOtherVariants && id == StellarisDlcs[0].Id ? new[] { "setup_stellaris_leviathans_story_pack.exe" } :
                includeOtherVariants && id == StellarisDlcs[3].Id ? ["stellaris_mod_4_6_1_95698.sh"] : [];
            await Add(id, "Stellaris: " + name, file, extras);
        }
        return result;

        async Task Add(string id, string name, string file, string[] extra)
        {
            result.Add(id, f.Root.CreateFile("Archive/Stellaris/" + file, "original for " + id));
            foreach (var other in extra) f.Root.CreateFile("Archive/Stellaris/" + other, "extra");
            var assignment = new GogArchiveAssignment(id, name, "Stellaris", id == Stellaris ? null : Stellaris,
                InstallerSets: [.. extra.Prepend(file).Select(name => new GogArchiveInstallerReference("Stellaris", name))]);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved,
                (await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings), assignment)).Status);
        }
    }
}
