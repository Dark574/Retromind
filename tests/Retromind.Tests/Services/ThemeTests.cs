using Avalonia.Controls;
using System.Xml.Linq;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class ThemeTests
{
    [Fact]
    public void Constructor_PreservesDisabledSecondaryVideoWhenBackgroundPathExists()
    {
        var theme = new Theme(
            new Border(),
            new ThemeSounds(),
            "/theme",
            secondaryBackgroundVideoPath: "Videos/background.mp4",
            secondaryVideoEnabled: false);

        Assert.False(theme.SecondaryVideoEnabled);
    }

    [Fact]
    public void Constructor_HomeSupportIsOptIn()
    {
        var classicTheme = new Theme(new Border(), new ThemeSounds(), "/theme");
        var homeTheme = new Theme(
            new Border(),
            new ThemeSounds(),
            "/theme",
            supportsHome: true);

        Assert.False(classicTheme.SupportsHome);
        Assert.True(homeTheme.SupportsHome);
    }

    [Fact]
    public void ProvidesSystemMenuHint_IsOptIn()
    {
        var hostHintTheme = new Border();
        var customHintTheme = new Border();

        ThemeProperties.SetProvidesSystemMenuHint(customHintTheme, true);

        Assert.False(ThemeProperties.GetProvidesSystemMenuHint(hostHintTheme));
        Assert.True(ThemeProperties.GetProvidesSystemMenuHint(customHintTheme));
    }

    [Theory]
    [InlineData("Arcade/theme.axaml")]
    [InlineData("ArchiveAtlas/theme.axaml")]
    [InlineData("Cinematic/theme.axaml")]
    [InlineData("Default/theme.axaml")]
    [InlineData("HorizontalRow/theme.axaml")]
    [InlineData("LivingRoom/theme.axaml")]
    [InlineData("Navigator/theme.axaml")]
    [InlineData("Prism/theme.axaml")]
    [InlineData("System/theme.axaml")]
    [InlineData("Wheel/theme.axaml")]
    public void ShippedRootTheme_DeclaresHomeSupport(string themePath)
    {
        var filePath = Path.Combine(AppContext.BaseDirectory, "Themes", themePath);
        var root = XDocument.Load(filePath).Root;
        var supportsHome = root?.Attributes().FirstOrDefault(attribute =>
            string.Equals(attribute.Name.LocalName, "ThemeProperties.SupportsHome", StringComparison.Ordinal));

        Assert.Equal("True", supportsHome?.Value);
    }

    [Fact]
    public void DefaultTheme_DoesNotRetainPreviousVideoFrameDuringFade()
    {
        var filePath = Path.Combine(AppContext.BaseDirectory, "Themes", "Default", "theme.axaml");
        var root = XDocument.Load(filePath).Root;
        var retainPreviousFrame = root?.Attributes().FirstOrDefault(attribute =>
            string.Equals(
                attribute.Name.LocalName,
                "ThemeProperties.VideoRetainPreviousFrameDuringFade",
                StringComparison.Ordinal));

        Assert.Equal("False", retainPreviousFrame?.Value);
    }

    [Fact]
    public void ArcadeTheme_QualifiesAsyncImageBindingWithRetromindAssembly()
    {
        var filePath = Path.Combine(AppContext.BaseDirectory, "Themes", "Arcade", "theme.axaml");
        var root = XDocument.Load(filePath).Root;
        var helpersNamespace = root?.GetNamespaceOfPrefix("helpers");
        var isLoadedBinding = root?
            .Descendants()
            .Attributes()
            .FirstOrDefault(attribute => attribute.Value.Contains(
                "(helpers:AsyncImageHelper.IsLoaded)",
                StringComparison.Ordinal));

        Assert.Equal(
            "clr-namespace:Retromind.Helpers;assembly=Retromind",
            helpersNamespace?.NamespaceName);
        Assert.NotNull(isLoadedBinding);
    }

    [Fact]
    public void PrismTheme_MixedCarouselBuffersItemsBeyondItsViewport()
    {
        var filePath = Path.Combine(AppContext.BaseDirectory, "Themes", "Prism", "theme.axaml");
        var root = XDocument.Load(filePath).Root;
        var carouselPanels = root?
            .Descendants()
            .Where(element => element.Name.LocalName == "VirtualizingStackPanel")
            .ToList();

        Assert.NotNull(carouselPanels);
        Assert.Single(carouselPanels);
        Assert.All(
            carouselPanels,
            panel => Assert.Equal("0.5", panel.Attribute("CacheLength")?.Value));
    }

    [Fact]
    public void VideoPreview_DoesNotRetainPreviousFrameByDefault()
    {
        Assert.False(ThemeProperties.VideoRetainPreviousFrameDuringFadeProperty.GetDefaultValue(typeof(Border)));
        Assert.False(CrossfadeVideoSurfaceControl.RetainPreviousSurfaceDuringFadeProperty
            .GetDefaultValue(typeof(CrossfadeVideoSurfaceControl)));
    }

    [Fact]
    public void GetThemeFilePath_UsesTheSuppliedViewScope()
    {
        using var temp = new TemporaryDirectory();
        var arcadeDirectory = temp.CreateDirectory("Arcade");
        var systemDirectory = temp.CreateDirectory("System", "C64");
        var arcadeAsset = temp.CreateFile("Arcade/Images/cabinet.png");
        var systemAsset = temp.CreateFile("System/C64/Images/frame.png");
        var arcadeView = new Border();
        var systemView = new Border();
        ThemeProperties.SetThemeBasePath(arcadeView, arcadeDirectory);
        ThemeProperties.SetThemeBasePath(systemView, systemDirectory);

        Assert.Equal(
            arcadeAsset,
            ThemeProperties.GetThemeFilePath("Images/cabinet.png", arcadeView));
        Assert.Equal(
            systemAsset,
            ThemeProperties.GetThemeFilePath("Images/frame.png", systemView));
    }

    [Fact]
    public void ReadXamlWithCache_RejectsOversizedTheme()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.CreateFile(
            "theme.axaml",
            new string('x', checked((int)ThemeLoader.MaxThemeXamlBytes + 1)));

        Assert.Throws<InvalidDataException>(() => ThemeLoader.ReadXamlWithCache(path));
    }

    [Theory]
    [InlineData("Fonts/ThemeFont.ttf")]
    [InlineData("ThemeFont.otf")]
    [InlineData("ThemeFont.ttc")]
    public void LooksLikeFontPath_AcceptsSupportedThemeFontPaths(string value)
    {
        Assert.True(ThemeFontFamilyConverter.LooksLikeFontPath(value));
    }

    [Theory]
    [InlineData("Arial")]
    [InlineData("IBM Plex Sans")]
    [InlineData("font.txt")]
    public void LooksLikeFontPath_RejectsSystemFontNamesAndUnsupportedFiles(string value)
    {
        Assert.False(ThemeFontFamilyConverter.LooksLikeFontPath(value));
    }
}
