using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Services.Stores.Gog;
using Xunit.Abstractions;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogInstallerSelectionTests(ITestOutputHelper output)
{
    private const GogInstallPlatform Windows = GogInstallPlatform.Windows;
    private const GogInstallPlatform Linux = GogInstallPlatform.Linux;

    [Theory]
    [InlineData(" de ", "exact", " DE ", 3)]
    [InlineData("fr", "fallback", "neutral", 2)]
    [InlineData(null, "english", "en-us", 4)]
    public async Task PlatformListAndPackageKeepTheSelectedGroupAndPartOrder(
        string? language, string group, string rawLanguage, int index)
    {
        using var api = new Api(["11"], ["11"]);
        var common = api.Part("a.bin", "data");
        api.AddProduct("11", "Fixture", [],
            api.Group("Windows", "neutral", "fallback", "9", api.Part("fallback.exe", "one"), common),
            api.Group("WINDOWS", " DE ", "exact", "1", api.Part("exact.exe", "two"), common),
            api.Group("windows", "en-us", "english", "2", api.Part("english.exe", "three"), common),
            api.Group("windows", "en", "later", "8", api.Part("later.exe", "four")),
            api.Group("LINUX", "fr", "linux", "1", api.Part("setup.sh", "linux")));
        await api.SignInAsync();

        var platforms = await api.Installer.GetAvailableInstallerPlatformsAsync("11");
        var package = Assert.IsType<GogInstallerPackage>(
            await api.Installer.ResolveInstallerPackageAsync("11", Windows, language, default));
        Assert.Equal([Linux, Windows], platforms);
        Assert.Equal(group, package.GroupId);
        Assert.Equal(rawLanguage, package.Language);
        Assert.Equal([group + ".exe", "a.bin"], package.Files.Select(file => file.FileName));
        Assert.Equal(["/products/11", "/products/11", $"/downlink/{index}", "/downlink/1",
            $"/checksum/{index}", "/checksum/1"], api.RequestPaths);
        Record(api, package, platforms);
    }

    [Fact]
    public async Task IncompleteExactMatchFailsBeforeResolvingAnyPartWithoutTryingNeutral()
    {
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Fixture", [],
            api.Group("windows", "neutral", "fallback", "2", api.Part("fallback.exe", "complete")),
            api.Group("windows", "de", "exact", "1", api.Part("setup.exe", "first"), new { id = "part2", size = 4 }));
        await api.SignInAsync();

        var platforms = await api.Installer.GetAvailableInstallerPlatformsAsync("11");
        Assert.Equal([Windows], platforms);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.Installer.ResolveInstallerPackageAsync("11", Windows, "de", default));
        Assert.Equal(["/products/11", "/products/11"], api.RequestPaths);
        Record(api, null, new { Platforms = platforms, Error = error.GetType().Name });
    }

    [Theory]
    [InlineData("windows", "de", false, false)]
    [InlineData(" WINDOWS ", "de", false, false)]
    [InlineData("windows", "fr", true, false)]
    [InlineData("windows", "", false, false)]
    [InlineData("windows", null, true, true)]
    public async Task IncompleteCompetitorStillCountsForVariantEvidence(
        string os, string? competitor, bool uniqueLanguage, bool onlyPlatform)
    {
        using var api = new Api(["11"], ["11"]);
        var main = api.Group("windows", "de", "selected", "1", api.Part("setup.exe", "game"));
        api.AddProduct("11", "Fixture", [], competitor == null ? [main] :
            [main, api.Group(os, competitor, "incomplete", "2", new { id = "other", size = 4 })]);
        await api.SignInAsync();

        var package = Assert.IsType<GogInstallerPackage>(
            await api.Installer.ResolveInstallerPackageAsync("11", Windows, "de", default));
        Assert.Equal("selected", package.GroupId);
        Assert.Equal(uniqueLanguage, package.UnambiguousLanguageOffer);
        Assert.Equal(onlyPlatform, package.OnlyPlatformOffer);

        var catalog = await api.Installer.ReadArchiveProductAsync("11", (await api.Auth.GetValidAccessTokenAsync())!, default);
        Assert.Equal(competitor == null, catalog.HasCompleteVariantList);
        Assert.Equal(competitor == null ? ["selected"] : new[] { "selected", "incomplete" },
            catalog.Groups.Select(item => item.Id));
        if (competitor != null)
            Assert.Equal(GogArchiveCheckIssue.MissingInstallerLink, catalog.Groups[1].FileListProblem?.Issue);
        Assert.Equal(["/products/11", "/downlink/1", "/checksum/1", "/products/11"], api.RequestPaths);
        Record(api, package, catalog.Groups.Select(item => new { item.Id, item.Language, item.HasConsistentFileList }));
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("", false, true)]
    [InlineData("   ", false, true)]
    [InlineData(" EN ", false, true)]
    [InlineData(null, true, false)]
    [InlineData("", true, false)]
    [InlineData("   ", true, false)]
    [InlineData(" EN ", true, true)]
    public async Task ArchiveReuseDistinguishesTheOriginalArgumentFromTheNormalizedUpdateRequest(
        string? language, bool update, bool reused)
    {
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Fixture", [],
            api.Group("windows", "en", "preferred", "1", api.Part("setup.exe", "game")),
            api.Group("windows", "fr", "other", "2", api.Part("autre.exe", "jeu")));
        await api.SignInAsync();
        var catalog = await api.Installer.ReadArchiveProductAsync("11", (await api.Auth.GetValidAccessTokenAsync())!, default);
        var offer = new GogArchiveOffer(Windows, "en", "preferred", "1",
            [new("setup.exe", 4, Convert.ToHexString(MD5.HashData("game"u8)))]);
        api.Installer.PublishUpdateOffer(new(api.Auth.CatalogAccountGeneration, new("11", "Fixture", null), offer,
            DateTimeOffset.UtcNow, FromArchive: true, UnambiguousLanguageOffer: true, OnlyPlatformOffer: false,
            FileList: GogInstallService.UpdateFileListKey(catalog.Groups[0].Parts)));

        var result = update
            ? await api.Installer.ResolveUpdatePackageAsync("11", Windows, language, default)
            : await api.Installer.ResolveInstallerPackageAsync("11", Windows, language, default, reuseCheckedOffer: true);
        var package = Assert.IsType<GogInstallerPackage>(result);
        Assert.Equal("preferred", package.GroupId);
        Assert.Equal("en", package.Language);
        Assert.Equal(reused, Assert.Single(package.Files).Url.Length == 0);
        Assert.Equal(reused ? ["/products/11", "/products/11"] :
            new[] { "/products/11", "/products/11", "/downlink/1", "/checksum/1" }, api.RequestPaths);
        Record(api, package, new { language, update, reused });
    }

    [Fact]
    public async Task OwnedDlcUsesTheSameFirstPreferredGroupsAsInstallationAndKeepsInstallerlessItems()
    {
        using var api = new Api(["11", "22", "33"], ["11"]);
        var groups = new[]
        {
            api.Group("windows", "neutral", "fallback", "9", api.Part("old.exe", "old")),
            api.Group("linux", "en", "linux", "1", api.Part("linux.sh", "game")),
            api.Group("windows", "en-us", "windows", "2", api.Part("windows.exe", "game")),
            api.Group("windows", "en", "later", "3", api.Part("later.exe", "game")),
            api.Group("linux", "en-us", "newer", "4", api.Part("newer.sh", "game"))
        };
        api.AddProduct("22", "Expansion", [], groups);
        var body = JsonSerializer.Serialize(new
        {
            expanded_dlcs = new object[]
            {
                new { id = "22", title = "Expansion", downloads = new { installers = groups } },
                new { id = "33", title = "Included" }
            }
        });
        api.Responses["/products/11"] = () => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        await api.SignInAsync();

        var catalog = await api.Installer.GetOwnedDlcCatalogAsync("11");
        Assert.Equal(["22", "33"], catalog.Select(item => item.ProductId));
        Assert.False(catalog[1].HasInstaller);
        Assert.Equal([Linux, Windows], catalog[0].AvailableInstallerPlatforms);
        foreach (var (platform, id, version, part) in new[] { (Linux, "linux", "1", 2), (Windows, "windows", "2", 3) })
        {
            var package = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync("22", platform));
            var metadata = Assert.IsType<GogDlcInstallerMetadata>(catalog[0].GetInstallerMetadata(platform));
            Assert.Equal(id, package.GroupId);
            Assert.Equal(version, package.Version);
            Assert.Equal(version, metadata.Version);
            var expected = SHA256.HashData(Encoding.UTF8.GetBytes($"https://api.gog.com/downlink/{part}|4"));
            Assert.Equal(GogDlcUpdateComparer.CatalogSignaturePrefix + Convert.ToHexString(expected), metadata.Signature);
            Record(api, package, metadata);
        }
        Assert.Equal(["/products/11", "/user/data/games", "/products/22", "/downlink/2", "/checksum/2",
            "/products/22", "/downlink/3", "/checksum/3"], api.RequestPaths);
    }

    [Theory]
    [InlineData("foreign", """{"downloads":{"installers":[{"os":"windows","language":"fr","files":[{"downlink":"link"}]}]}}""", false)]
    [InlineData("invalid-files", """{"downloads":{"installers":[{"os":"windows","language":"de","files":false}]}}""", false)]
    [InlineData("empty-link", """{"downloads":{"installers":[{"os":"windows","language":"de","files":[{"downlink":""}]}]}}""", false)]
    [InlineData("invalid-downloads", """{"downloads":[]}""", false)]
    [InlineData("invalid-installer", """{"downloads":{"installers":[null]}}""", true)]
    [InlineData("invalid-part", """{"downloads":{"installers":[{"os":"windows","language":"de","files":[null]}]}}""", true)]
    public async Task NoMatchAndMalformedPartsDoNotResolveLinks(string scenario, string json, bool invalid)
    {
        using var api = new Api(["11"], ["11"]);
        api.Responses["/products/11"] = () => new(HttpStatusCode.OK) { Content = new StringContent(json) };
        await api.SignInAsync();
        var task = api.Installer.ResolveInstallerPackageAsync("11", Windows, "de", default);
        if (invalid) await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        else Assert.Null(await task);
        Assert.Equal(["/products/11"], api.RequestPaths);
        Record(api, null, new { scenario, json, Result = invalid ? nameof(InvalidOperationException) : "none" });
    }

    private void Record(Api api, GogInstallerPackage? package, object details) =>
        output.WriteLine(JsonSerializer.Serialize(new
        {
            package?.GroupId, package?.Language, package?.Version, package?.Platform,
            package?.UnambiguousLanguageOffer, package?.OnlyPlatformOffer,
            Files = package?.Files.Select(file => file.FileName), details, api.RequestPaths
        }));
}
