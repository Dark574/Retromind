using System.Text.Json;
using Retromind.Services.Stores.Gog;
using Xunit.Abstractions;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogInstallerSelectorTests(ITestOutputHelper output)
{
    private static JsonDocument Product(params object[] installers) =>
        JsonSerializer.SerializeToDocument(new { downloads = new { installers } });

    private static object Group(string id, string? language, string os = "windows", string version = "1") =>
        new { id, os, language, version, files = new[] { new { downlink = id } } };

    [Fact]
    public void PlatformsIgnoreLanguageAndDuplicatesButRequireAnUnpaddedSupportedOs()
    {
        using var product = Product(
            Group("w1", "fr", "WINDOWS"), Group("unknown", "en", "mac"),
            Group("l1", null, "LiNuX"), Group("w2", "en", "Windows"), Group("l2", "es", "linux"));
        var platforms = GogInstallerSelector.AvailablePlatforms(product.RootElement);
        Assert.Equal([GogInstallPlatform.Linux, GogInstallPlatform.Windows], platforms);
        Assert.True(GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Linux, out var linux));
        Assert.Equal("l1", linux.GetProperty("id").GetString());

        using var other = Product(Group("a", "en", " linux "), Group("b", "en", "windows "), Group("c", "en", "osx"));
        Assert.Empty(GogInstallerSelector.AvailablePlatforms(other.RootElement));
        Assert.False(GogInstallerSelector.TrySelect(other.RootElement, GogInstallPlatform.Linux, out _));
        Assert.False(GogInstallerSelector.TrySelect(other.RootElement, GogInstallPlatform.Windows, out _));
        output.WriteLine($"Platforms={string.Join(",", platforms)} Linux={linux.GetRawText()} padded=none");
    }

    [Theory]
    [InlineData(" de ", "neutral", " DE ", "second")]
    [InlineData("DE", "de", "neutral", "first")]
    [InlineData("de", "DE", " de ", "first")]
    [InlineData("de", "en", " Neutral ", "second")]
    [InlineData("de", "en", "de-de", null)]
    [InlineData("en", "en-us", "neutral", "second")]
    [InlineData("de", null, "", null)]
    [InlineData(null, "en", "en-US", "first")]
    [InlineData(null, " EN-us ", "EN", "first")]
    [InlineData(null, "neutral", " EN-us ", "second")]
    [InlineData(null, "fr", "neutral", "first")]
    [InlineData(null, "", "fr", "first")]
    [InlineData("", "fr", "en", "second")]
    [InlineData("   ", null, "En", "second")]
    public void LanguageRankKeepsResponseOrderRegardlessOfVersion(
        string? requested, string? first, string? second, string? expected)
    {
        using var product = Product(Group("other", requested, "linux"),
            Group("first", first, version: "1.0"), Group("second", second, version: "9.0"));
        var found = GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Windows, out var selected, requested);
        Assert.Equal(expected != null, found);
        Assert.Equal(expected, found ? selected.GetProperty("id").GetString() : null);
        if (!found) Assert.Equal(JsonValueKind.Undefined, selected.ValueKind);
        output.WriteLine(found ? selected.GetRawText() : "none");
    }

    [Fact]
    public void AbsentLanguageIsEligibleOnlyWithoutARequest()
    {
        using var product = Product(new { os = "linux", files = new[] { new { downlink = "part" } } });
        Assert.True(GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Linux, out var selected));
        Assert.False(GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Linux, out _, "de"));
        output.WriteLine(selected.GetRawText());
    }

    [Theory]
    [InlineData("no-downloads", "{}")]
    [InlineData("null-downloads", """{"downloads":null}""")]
    [InlineData("array-downloads", """{"downloads":[]}""")]
    [InlineData("no-installers", """{"downloads":{}}""")]
    [InlineData("object-installers", """{"downloads":{"installers":{}}}""")]
    [InlineData("null-installers", """{"downloads":{"installers":null}}""")]
    [InlineData("empty-installers", """{"downloads":{"installers":[]}}""")]
    [InlineData("no-files", """{"downloads":{"installers":[{"os":"linux"}]}}""")]
    [InlineData("object-files", """{"downloads":{"installers":[{"os":"linux","files":{}}]}}""")]
    [InlineData("null-files", """{"downloads":{"installers":[{"os":"linux","files":null}]}}""")]
    [InlineData("empty-files", """{"downloads":{"installers":[{"os":"linux","files":[]}]}}""")]
    [InlineData("unusable-links", """{"downloads":{"installers":[{"os":"linux","files":[{},{"downlink":""},{"downlink":"  "},{"downlink":false}]}]}}""")]
    public void MissingOrUnusableGroupsOfferNoPlatformOrInstaller(string scenario, string json)
    {
        using var product = JsonDocument.Parse(json);
        Assert.Empty(GogInstallerSelector.AvailablePlatforms(product.RootElement));
        Assert.False(GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Linux, out var selected));
        Assert.Equal(JsonValueKind.Undefined, selected.ValueKind);
        output.WriteLine($"{scenario} {json} Platforms=[] selection=none");
    }

    [Fact]
    public void NumericFieldsKeepTheExistingGogStringConversion()
    {
        using var product = Product(new { os = "linux", language = 42, files = new[] { new { downlink = 7 } } });
        Assert.Equal([GogInstallPlatform.Linux], GogInstallerSelector.AvailablePlatforms(product.RootElement));
        Assert.True(GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Linux, out var selected, "42"));
        output.WriteLine(selected.GetRawText());
    }

    [Fact]
    public void OneLinkQualifiesTheWholeGroupWithoutReorderingOrValidatingParts()
    {
        using var product = Product(Group("fallback", "neutral"),
            new { os = "windows", id = "exact", language = "de", files = new object[] { new { downlink = "z" }, new { }, new { downlink = "a" } } });
        Assert.Equal([GogInstallPlatform.Windows], GogInstallerSelector.AvailablePlatforms(product.RootElement));
        Assert.True(GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Windows, out var selected, "de"));
        Assert.Equal("exact", selected.GetProperty("id").GetString());
        var files = selected.GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(["z", null, "a"], files.Select(file => GogJsonValueReader.ReadString(file, "downlink")));
        output.WriteLine(selected.GetRawText());
    }

    [Theory]
    [InlineData("null-product", "null")]
    [InlineData("invalid-installer", """{"downloads":{"installers":[false]}}""")]
    [InlineData("invalid-part", """{"downloads":{"installers":[{"os":"linux","files":[null]}]}}""")]
    [InlineData("invalid-after-match", """{"downloads":{"installers":[{"os":"linux","language":"en","files":[{"downlink":"link"}]},42]}}""")]
    public void NonObjectElementsKeepTheOriginalExceptionsEvenAfterAPreferredMatch(string scenario, string json)
    {
        using var product = JsonDocument.Parse(json);
        var platforms = Assert.Throws<InvalidOperationException>(() => GogInstallerSelector.AvailablePlatforms(product.RootElement));
        var selection = Assert.Throws<InvalidOperationException>(() =>
            GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Linux, out _));
        output.WriteLine($"{scenario} {json} Platforms={platforms.GetType().Name} selection={selection.GetType().Name}");
    }

    [Fact]
    public void SelectionSkipsOtherPlatformsAndLanguagesBeforeInspectingFiles()
    {
        using var product = Product(new { os = "linux", files = new[] { 42 } },
            new { os = "windows", language = "fr", files = new[] { 42 } }, Group("pick", "de"));
        Assert.True(GogInstallerSelector.TrySelect(product.RootElement, GogInstallPlatform.Windows, out var selected, "de"));
        Assert.Equal("pick", selected.GetProperty("id").GetString());
        var error = Assert.Throws<InvalidOperationException>(() => GogInstallerSelector.AvailablePlatforms(product.RootElement));
        output.WriteLine($"Platforms={error.GetType().Name} selection={selected.GetRawText()}");
    }
}
