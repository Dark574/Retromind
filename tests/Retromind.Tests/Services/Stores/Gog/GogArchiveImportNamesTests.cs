using System.Text.Json;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveImportNamesTests
{
    // Installer names from the archive audit, with explicit expectations for the filename fallback.
    private sealed record CorpusCase(string Case, string FileName, string ProductTitle, string? SearchTitle,
        string? InstallerLabel, string? PackageBuild);

    public static IEnumerable<object?[]> CatalogueCases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "GogInstallerNames.json");
        var cases = JsonSerializer.Deserialize<CorpusCase[]>(File.ReadAllText(path))!;
        return cases.Select(item => new object?[]
        {
            item.Case, item.FileName, item.ProductTitle, item.SearchTitle, item.InstallerLabel, item.PackageBuild
        });
    }

    [Theory]
    [MemberData(nameof(CatalogueCases))]
    public void ReadsAuditedNamesWithTheKnownProduct(string scenario, string filename, string product,
        string? title, string? version, string? build)
    {
        var result = GogArchiveImportNames.ReadImportName(filename, product);

        if (title != null)
            Assert.True(result.SearchTitle == title, $"{scenario}: expected the title '{title}', got '{result.SearchTitle}'.");
        Assert.Equal(version, result.DisplayVersion);
        Assert.Equal(build, result.PackageBuild);
    }

    [Theory]
    [InlineData("setup_station_2024_complete_edition_1.2_build_18403_(84298).exe", "station 2024 complete edition", "1.2 build 18403")]
    [InlineData("setup_station_2024_complete_edition_beta_1.2_(84298).exe", "station 2024 complete edition", "beta 1.2")]
    [InlineData("setup_station_2024_complete_edition_1.2_alpha_(84298).exe", "station 2024 complete edition", "1.2 alpha")]
    [InlineData("setup_station_alpha_1.2_(84298).exe", "station alpha", "1.2")]
    [InlineData("setup_station_2.1_3.0_build_5_(84298).exe", "station", null)]
    [InlineData("setup_station_2024_02_31_(84298).exe", "station", null)]
    [InlineData("setup_station_v1_(84298).exe", "station", "v1")]
    [InlineData("setup_dice_v_1.2_(84298).exe", "dice 5", "1.2")]
    public void UsesVersionSyntaxWithoutLosingLiteralTitleTokens(string filename, string title, string? label)
    {
        var name = GogArchiveImportNames.ReadImportName(filename, title);
        Assert.Equal(label, name.DisplayVersion);
        if (label != null)
            Assert.Contains(title, name.Stems);
    }

    [Fact]
    public void ParenthesizedYearCanBelongToTheProductTitle()
    {
        const string filename = "setup_doom_(2016).exe";

        var generic = GogArchiveImportNames.ReadImportName(filename);
        Assert.Contains("doom", generic.Stems);
        Assert.Contains("doom 2016", generic.Stems);
        Assert.Null(generic.PackageBuild);
        Assert.Null(generic.DisplayVersion);

        var matched = GogArchiveImportNames.ReadImportName(filename, "DOOM (2016)");
        Assert.Equal("doom 2016", Assert.Single(matched.Stems));
        Assert.Null(matched.PackageBuild);
        Assert.Null(matched.DisplayVersion);
    }

    [Theory]
    [InlineData("terraria_v1_4_6_2_95705.sh", null)]
    [InlineData("setup_terraria_v1_(95705).exe", "v1")]
    [InlineData("setup_terraria_v1.4.6.2_(95705).exe", "v1.4.6.2")]
    public void VersionPrefixIsNeverANumberedProductAlternative(string filename, string? version)
    {
        var name = GogArchiveImportNames.ReadImportName(filename);

        Assert.Equal("terraria", Assert.Single(name.Stems));
        Assert.Null(name.PossibleNumberedTitle);
        Assert.Equal(version, name.DisplayVersion);
    }
}
