using Avalonia.Media;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class SystemResourceCatalogTests
{
    [Theory]
    [InlineData("Default", Stretch.Uniform, 0)]
    [InlineData("C64", Stretch.Uniform, 2)]
    [InlineData("GBA", Stretch.UniformToFill, 1)]
    public void ShippedDefinitions_ResolveTheirReferenceGeometryAndHardware(string id, Stretch stretch, int images)
    {
        var resources = SystemResourceCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Themes"), id);
        Assert.NotNull(resources);
        Assert.Equal(stretch, resources.VideoStretch);
        Assert.Equal(images, resources.Hardware.Count);
        Assert.All(resources.Hardware, image => Assert.True(File.Exists(image.Path)));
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
