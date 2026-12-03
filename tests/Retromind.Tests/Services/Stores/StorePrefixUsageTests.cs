using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores;

public sealed class StorePrefixUsageTests
{
    [Theory]
    [InlineData("Prefixes/Shared", null, null, "wine", true)]
    [InlineData("Prefixes/Other", "WINEPREFIX", "{shared}", "wine", true)]
    [InlineData(null, "WINEPREFIX", "{shared}", "wine", true)]
    [InlineData(null, "WINEPREFIX", "{shared}/pfx", "wine", true)]
    [InlineData(null, "WINEPREFIX", "{other}", "wine", false)]
    [InlineData(null, "WINEPREFIX", "relative/wine", "wine", false)]
    [InlineData(null, "WINEPREFIX", "", "wine", false)]
    [InlineData(null, "STEAM_COMPAT_DATA_PATH", "Library/Prefixes/Shared", "proton", true)]
    [InlineData(null, "STEAM_COMPAT_DATA_PATH", "Library/Prefixes/Shared", "wine", false)]
    [InlineData(null, "STEAM_COMPAT_DATA_PATH", "{shared}", "custom-runner", true)]
    [InlineData(null, "STEAM_COMPAT_DATA_PATH", "{other}", "proton", false)]
    public void ChecksStoredAndEffectivePrefixWithoutCreatingIt(
        string? storedPath, string? variable, string? value, string launcher, bool expected)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var shared = root.GetPath("Library", "Prefixes", "Shared");
        var other = root.GetPath("Library", "Prefixes", "Other");
        var uninstalling = new MediaItem("Uninstalling") { PrefixPath = shared };
        var candidate = new MediaItem("Uninstalled game")
        {
            MediaType = MediaType.Emulator,
            LauncherPath = launcher,
            PrefixPath = storedPath
        };
        if (variable != null)
            candidate.EnvironmentOverrides[variable] = value!.Replace("{shared}", shared).Replace("{other}", other);
        ObservableCollection<MediaNode> roots = [new MediaNode { Items = [uninstalling, candidate] }];

        Assert.Equal(expected, new StorePrefixUsage(shared, true, new AppSettings()).IsUsedByAnotherItem(roots, uninstalling));
        Assert.Empty(Directory.GetFileSystemEntries(root.RootPath));
        Assert.Equal(storedPath, candidate.PrefixPath);
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void UsesEffectiveEmulatorAndCategoryOverrides(
        bool categorySetsShared, bool nestedCategoryOverrides, bool itemOverrides, bool expected)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var shared = root.GetPath("Library", "Prefixes", "Shared");
        var other = root.GetPath("Library", "Prefixes", "Other");
        var emulator = new EmulatorConfig
        {
            Id = "wine-emulator", Path = "wine",
            EnvironmentOverrides = new() { ["WINEPREFIX"] = categorySetsShared ? other : shared }
        };
        var settings = new AppSettings { Emulators = [emulator] };
        var uninstalling = new MediaItem("Uninstalling") { PrefixPath = shared };
        var candidate = new MediaItem("Game") { MediaType = MediaType.Emulator };
        if (itemOverrides)
            candidate.EnvironmentOverrides["WINEPREFIX"] = other;
        var parent = new MediaNode { DefaultEmulatorId = emulator.Id };
        if (categorySetsShared)
            parent.EnvironmentOverrides = new() { ["WINEPREFIX"] = shared };
        var child = new MediaNode { Items = [candidate] };
        if (nestedCategoryOverrides)
            child.EnvironmentOverrides = new() { ["WINEPREFIX"] = other };
        parent.Children.Add(child);
        ObservableCollection<MediaNode> roots = [new MediaNode { Items = [uninstalling] }, parent];

        Assert.Equal(expected, new StorePrefixUsage(shared, true, settings).IsUsedByAnotherItem(roots, uninstalling));
    }

    [Fact]
    public void ResolvesSymlinksAndKeepsLinuxCaseIdentity()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var compatRoot = root.CreateDirectory("Library", "Prefixes", "Shared");
        var pfx = root.CreateDirectory("Library", "Prefixes", "Shared", "pfx");
        var alias = root.GetPath("Library", "Prefixes", "alias");
        Directory.CreateSymbolicLink(alias, "Shared");
        var uninstalling = new MediaItem("Uninstalling") { PrefixPath = pfx };
        var candidate = new MediaItem("Game") { LauncherPath = "wine" };
        ObservableCollection<MediaNode> roots = [new MediaNode { Items = [uninstalling, candidate] }];
        var usage = new StorePrefixUsage(pfx, true, new AppSettings());

        candidate.EnvironmentOverrides["WINEPREFIX"] = Path.Combine(alias, "pfx");
        Assert.True(usage.IsUsedByAnotherItem(roots, uninstalling));
        candidate.EnvironmentOverrides["WINEPREFIX"] = compatRoot;
        Assert.True(usage.IsUsedByAnotherItem(roots, uninstalling));
        candidate.EnvironmentOverrides["WINEPREFIX"] = Path.Combine(compatRoot, "PFX");
        Assert.False(usage.IsUsedByAnotherItem(roots, uninstalling));
        candidate.EnvironmentOverrides["WINEPREFIX"] = Path.Combine(alias, "missing");
        Assert.False(usage.IsUsedByAnotherItem(roots, uninstalling));
        Directory.CreateSymbolicLink(root.GetPath("broken"), "missing-target");
        candidate.EnvironmentOverrides["WINEPREFIX"] = root.GetPath("broken");
        Assert.False(usage.IsUsedByAnotherItem(roots, uninstalling));
    }

    [Theory]
    [InlineData("install")]
    [InlineData("launch")]
    [InlineData("asset")]
    [InlineData("category-asset")]
    public void ProtectsPhysicalInstallReferences(string kind)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var target = root.CreateDirectory("Library/Games/Target/Subgame");
        Directory.CreateSymbolicLink(root.GetPath("alias"), root.GetPath("Library/Games/Target"));
        var item = new MediaItem("Target");
        var other = new MediaItem("Other");
        var category = new MediaNode { Items = [item, other] };
        switch (kind)
        {
            case "install": other.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = "alias/Subgame"; break;
            case "launch": other.Files = [new MediaFileRef { Path = root.GetPath("alias/Subgame/game.exe") }]; break;
            case "asset": other.Assets.Add(new MediaAsset { RelativePath = "alias/Subgame/cover.png" }); break;
            case "category-asset": category.Assets.Add(new MediaAsset { RelativePath = "alias/Subgame/cover.png" }); break;
        }

        var settings = new AppSettings();
        Assert.True(new StorePrefixUsage(Path.GetDirectoryName(target)!, false, settings).IsUsedByAnotherItem([category], item));
        Assert.True(new StorePrefixUsage(root.GetPath("alias"), false, settings).IsUsedByAnotherItem([category], item));
    }

    [Theory]
    [InlineData("WINEPREFIX")]
    [InlineData("STEAM_COMPAT_DATA_PATH")]
    public void ReadsLiteralEnvWrapperAssignments(string variable)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var target = root.CreateDirectory("Library/Prefixes/Shared Prefix");
        var item = new MediaItem("Target");
        var other = new MediaItem("Other") { MediaType = MediaType.Native };
        var category = new MediaNode
        {
            Items = [item, other],
            NativeWrappersOverride = [new LaunchWrapper { Path = "/usr/bin/env", Args = $"{variable}=\"{target}\" {{file}}" }]
        };

        Assert.True(new StorePrefixUsage(target, true, new AppSettings()).IsUsedByAnotherItem([category], item));
    }

    [Fact]
    public void ProtectsKnownTargetOfDanglingReferenceWithoutBlockingUnrelatedPaths()
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var target = root.CreateDirectory("Library/Games/Target");
        var broken = root.GetPath("alias");
        Directory.CreateSymbolicLink(broken, Path.Combine(target, "offline-prefix"));
        var item = new MediaItem("Target");
        var other = new MediaItem("Other") { PrefixPath = broken };
        ObservableCollection<MediaNode> roots = [new MediaNode { Items = [item, other] }];

        Assert.True(new StorePrefixUsage(target, false, new AppSettings()).IsUsedByAnotherItem(roots, item));
        Assert.False(new StorePrefixUsage(root.GetPath("Library/Games/Independent"), false, new AppSettings())
            .IsUsedByAnotherItem(roots, item));
    }

    private static EnvironmentVariableScope UseDataRoot(TemporaryDirectory root) =>
        new(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
}
