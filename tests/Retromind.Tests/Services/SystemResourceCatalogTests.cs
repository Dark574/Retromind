using Avalonia;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using SkiaSharp;

namespace Retromind.Tests.Services;

public sealed class SystemResourceCatalogTests
{
    [Theory]
    [InlineData("Default", Stretch.UniformToFill, 0)]
    [InlineData("C64", Stretch.UniformToFill, 2)]
    [InlineData("GBA", Stretch.UniformToFill, 1)]
    [InlineData("Amiga", Stretch.Uniform, 2)]
    [InlineData("MAME", Stretch.Uniform, 1)]
    [InlineData("MegaDrive", Stretch.UniformToFill, 2)]
    [InlineData("PC", Stretch.Uniform, 3)]
    [InlineData("PS1", Stretch.UniformToFill, 2)]
    [InlineData("PS2", Stretch.UniformToFill, 1)]
    [InlineData("SNES", Stretch.UniformToFill, 2)]
    public void ShippedDefinitions_ResolveTheirReferenceGeometryAndHardware(string id, Stretch stretch, int images)
    {
        var resources = SystemResourceCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Themes"), id);
        Assert.NotNull(resources);
        Assert.Equal(stretch, resources.VideoStretch);
        Assert.Equal(images, resources.Hardware.Count);
        Assert.All(resources.Hardware, image =>
        {
            Assert.EndsWith(".webp", image.Path);
            using var bitmap = SKBitmap.Decode(image.Path);
            Assert.NotNull(bitmap);
            Assert.True(bitmap.Width > 0 && bitmap.Height > 0);
        });
    }

    [Fact]
    public void C64ScreenExtendsBehindTheEntireTransparentMonitorOpening()
    {
        var resources = Assert.IsType<SystemResources>(
            SystemResourceCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Themes"), "C64"));
        var monitor = resources.Hardware[0].Bounds;
        // Transparent aperture in the original 942 × 911 monitor image.
        var aperture = new Rect(112, 140, 717, 521);
        var scale = Math.Min(monitor.Width / 942.0, monitor.Height / 911.0);
        var left = monitor.X + (monitor.Width - 942 * scale) / 2;
        var top = monitor.Y + (monitor.Height - 911 * scale) / 2;
        var visibleOpening = new Rect(left + aperture.X * scale, top + aperture.Y * scale,
            aperture.Width * scale, aperture.Height * scale);

        var screen = resources.Screen;
        Assert.True(new Rect(screen.X, screen.Y, screen.Width, screen.Height).Contains(visibleOpening));
    }

    [Theory]
    [InlineData("Amiga", 303, 247, 788, 581)]
    [InlineData("MAME", 224, 320, 576, 400)]
    [InlineData("MegaDrive", 285, 154, 967, 678)]
    [InlineData("PC", 19, 20, 1120, 630)]
    [InlineData("PS1", 150, 164, 1045, 770)]
    [InlineData("SNES", 312, 111, 911, 652)]
    public void ConvertedScreenPreservesItsPositionInTheOriginalFrame(string id, int x, int y, int width, int height)
    {
        var themes = Path.Combine(AppContext.BaseDirectory, "Themes");
        var resources = Assert.IsType<SystemResources>(SystemResourceCatalog.Load(themes, id));
        var frame = resources.Hardware[0];
        Assert.All(resources.Hardware, layer => Assert.StartsWith(Path.Combine(themes, "System", id, "Images"), layer.Path));
        Assert.True(frame.InFrontOfScreen);
        Assert.Equal(new SystemSceneRect(x + frame.Bounds.X, y + frame.Bounds.Y, width, height), resources.Screen);
    }

    [Fact]
    public void BundledPs2FramePreservesThePortalColorsAndWidescreenOpening()
    {
        var resources = Assert.IsType<SystemResources>(
            SystemResourceCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Themes"), "PS2"));
        Assert.Equal(new SystemSceneRect(150, 86, 1152, 648), resources.Screen);
        var frame = Assert.IsAssignableFrom<IReadOnlyList<SystemFrameLayer>>(resources.Frame);
        Assert.Equal(6, frame.Count);
        Assert.Equal(Color.Parse("#B0040712"), frame[0].Fill);
        Assert.Equal(Color.Parse("#C03568FF"), frame[1].Stroke);
        Assert.Equal(4, frame[1].StrokeThickness);
        Assert.Equal(Color.Parse("#38A8FF"), frame[4].Fill);
    }

    [Theory]
    [InlineData(99, "#000000", "#224488", 1, 1)]
    [InlineData(0, "invalid", "#224488", 1, 1)]
    [InlineData(0, "#000000", "invalid", 1, 1)]
    [InlineData(0, "#000000", "#224488", 0, 1)]
    [InlineData(0, "#000000", "#224488", 5, 1)]
    [InlineData(0, "#000000", "#224488", 1, 12)]
    public void InvalidPortalGeometryColorsOrLayerCountRejectsDefinition(
        int x, string fill, string stroke, int thickness, int copies)
    {
        using var temp = new TemporaryDirectory();
        temp.CreateFile("SystemResources/Own/Images/frame.png", "path fixture");
        var definition = Definition(1, 100, "Images/frame.png").TrimEnd()[..^1];
        var layer = $$"""{ "Bounds": { "X": {{x}}, "Y": 0, "Width": 8, "Height": 8 }, "Fill": "{{fill}}", "Stroke": "{{stroke}}", "StrokeThickness": {{thickness}} }""";
        temp.CreateFile("SystemResources/Own/system.json", definition + ",\"Frame\":[" + string.Join(',', Enumerable.Repeat(layer, copies)) + "]}");
        Assert.Null(SystemResourceCatalog.Load(temp.RootPath, "Own"));
    }

    [Theory]
    [InlineData(2, 100, "Images/frame.png")]
    [InlineData(1, 0, "Images/frame.png")]
    [InlineData(1, 100, "../frame.png")]
    [InlineData(1, 100, "Images/missing.png")]
    public void InvalidVersionGeometryOrRequiredImageRejectsDefinition(int version, int width, string image)
    {
        using var temp = new TemporaryDirectory();
        temp.CreateFile("SystemResources/Custom/Images/frame.png", "path fixture");
        temp.CreateFile("SystemResources/Custom/system.json", Definition(version, width, image));
        Assert.Null(SystemResourceCatalog.Load(temp.RootPath, "Custom"));
        Assert.Null(SystemResourceCatalog.Load(temp.RootPath, "../Custom"));
    }

    [Fact]
    public void RelativeImagesArePortableAndSymlinksAreRejected()
    {
        using var temp = new TemporaryDirectory();
        var image = temp.CreateFile("SystemResources/Own/Images/real.png", "path fixture");
        temp.CreateFile("SystemResources/Own/system.json", Definition(1, 100, "Images/real.png"));
        Assert.Equal(image, Assert.Single(SystemResourceCatalog.Load(temp.RootPath, "Own")!.Hardware).Path);
        var outside = temp.CreateFile("outside.png", "outside fixture");
        File.CreateSymbolicLink(temp.GetPath("SystemResources", "Own", "Images", "link.png"), outside);
        File.WriteAllText(temp.GetPath("SystemResources", "Own", "system.json"), Definition(1, 100, "Images/link.png"));
        Assert.Null(SystemResourceCatalog.Load(temp.RootPath, "Own"));
    }

    [Fact]
    public void ModifiedLegacyLayoutKeepsPrecedenceOverBundledDefinition()
    {
        using var temp = new TemporaryDirectory();
        var shipped = Path.Combine(AppContext.BaseDirectory, "Themes", "SystemResources", "Default", "system.json");
        temp.CreateFile("SystemResources/Default/system.json", File.ReadAllText(shipped));
        Assert.NotNull(SystemResourceCatalog.Load(temp.RootPath, "Default"));
        temp.CreateFile("System/Default/theme.axaml", "locally altered layout");
        Assert.Null(SystemResourceCatalog.Load(temp.RootPath, "Default"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void StockLayoutsAndDefinitionsCanUpdateIndependently(bool oldLayout, bool oldDefinition)
    {
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(AppContext.BaseDirectory, "Themes");
        const string layoutPath = "System/C64/theme.axaml";
        const string definitionPath = "SystemResources/C64/system.json";
        var definition = File.ReadAllText(Path.Combine(source, definitionPath));
        using var document = System.Text.Json.JsonDocument.Parse(definition);
        var definitionHash = document.RootElement.GetProperty("LegacyLayoutSha256").GetString()!;
        var formats = Assert.IsType<StockThemeArtwork.SystemFormats>(
            StockThemeArtwork.GetSystemFormats("C64", definitionHash));
        var layout = File.ReadAllText(Path.Combine(source, layoutPath));
        if (oldLayout)
            layout = layout.Replace(".webp", ".png");
        if (oldDefinition)
            definition = definition.Replace(".webp", ".png").Replace(definitionHash, formats.PngLayoutHash);
        var installedLayout = temp.CreateFile(layoutPath, layout);
        temp.CreateFile(definitionPath, definition);
        var images = new[]
        {
            "Images/commodore-1702-monitor-frame",
            "Images/commodore-64-public-domain"
        };
        var expected = images.Select(image => temp.CreateFile(
            "System/C64/" + image + (oldLayout ? ".png" : ".webp"), "portable artwork")).ToArray();

        var resources = Assert.IsType<SystemResources>(SystemResourceCatalog.Load(temp.RootPath, "C64"));
        Assert.Equal(expected, resources.Hardware.Select(image => image.Path));
        File.AppendAllText(installedLayout, "<!-- local customization -->");
        Assert.Null(SystemResourceCatalog.Load(temp.RootPath, "C64"));
    }

    [Fact]
    public void StockGbaDefinitionLoadsItsDedicatedResourceImage()
    {
        var themes = Path.Combine(AppContext.BaseDirectory, "Themes");
        var resources = Assert.IsType<SystemResources>(SystemResourceCatalog.Load(themes, "GBA"));
        Assert.Equal(Path.Combine(themes, "SystemResources", "GBA", "Images", "gba-indigo-frame.webp"),
            Assert.Single(resources.Hardware).Path);
    }

    private static string Definition(int version, int width, string path) =>
        $$"""
        {
          "Version": {{version}},
          "Name": "Own display",
          "Surface": { "Width": 100, "Height": 100 },
          "Screen": { "X": 0, "Y": 0, "Width": {{width}}, "Height": 100 },
          "VideoStretch": "Uniform",
          "Accent": "#D0D0E0",
          "Ambient": "#112233",
          "Hardware": [{ "Path": "{{path}}", "Bounds": { "X": 0, "Y": 0, "Width": 80, "Height": 80 } }]
        }
        """;
}
