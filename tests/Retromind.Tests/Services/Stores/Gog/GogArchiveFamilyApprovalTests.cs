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
    public async Task HistoricalFamilyApprovalsRemainIndividualAndCannotAuthorizeNewPublications()
    {
        using var f = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var all = await SaveStellarisFamily(f, includeOtherVariants: true);
        var unproven = new GogOriginalVariant(GogInstallPlatform.Linux, null, null);
        var sets = await f.Store.ReadOriginalsAsync(f.Settings);
        GogOriginalSet Set(string id) => sets.Single(set => set.Key.ProductId == id &&
            Path.GetFileName(all[id]) == set.Key.Installer.FileName);
        await f.Store.SeedHistoricalOriginalsAsync(f.Settings,
        [
            new(Set(Stellaris), GogOriginalDecisionKind.Approved, unproven),
            new(Set(StellarisDlcs[0].Id), GogOriginalDecisionKind.Approved, unproven),
            new(Set(StellarisDlcs[1].Id), GogOriginalDecisionKind.Excluded),
            new(Set(StellarisDlcs[2].Id), GogOriginalDecisionKind.Revoked)
        ]);
        var previous = (await f.Store.ReadOriginalsAsync(f.Settings)).ToDictionary(set => set.Key, set => set.Decision);
        var auth = GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid(), publicationBased: true);
        await f.Publish(Stellaris, "4.6.2", "new base", platform: GogInstallPlatform.Linux,
            installerFileName: "stellaris_4_6_2_95891.sh", installAuthorization: auth);
        var dlc = StellarisDlcs[0];
        await f.Publish(dlc.Id, "4.6.2", "new DLC", platform: GogInstallPlatform.Linux, parent: Stellaris,
            installerFileName: "leviathans_4_6_2.sh", installAuthorization: auth);
        using var watch = new GogArchiveManifestTests.OpenMonitor(all.Values.ToArray());
        await f.Store.RunCompletionCleanupAsync(f.Settings, [], [], () => true);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), f.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(r => r.Name == StellarisOriginal);
        Assert.True(model.CanRevokeOriginal);
        await model.RevokeOriginal.ExecuteAsync(null);
        var after = await f.Store.ReadOriginalsAsync(f.Settings);
        Assert.Equal(GogOriginalDecisionKind.Revoked, after.Single(s => s.Key == Set(Stellaris).Key).Decision!.Kind);
        foreach (var set in after.Where(s => s.Key != Set(Stellaris).Key && previous.ContainsKey(s.Key)))
            Assert.Equal(previous[set.Key]?.Revision, set.Decision?.Revision);
        Assert.All(all.Values, path => Assert.True(File.Exists(path)));
        Assert.Empty(api.RequestPaths);
        Assert.False(watch.HasActivity());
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
