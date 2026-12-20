using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogInstallDirectorySafetyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Assess_InvalidPath_ReturnsInvalidPath(string? installPath)
    {
        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.InvalidPath, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/usr")]
    [InlineData("/usr/local/share")]
    [InlineData("/etc")]
    [InlineData("/var/lib")]
    public void Assess_DangerousLinuxPath_ReturnsDangerousPath(string installPath)
    {
        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.DangerousPath, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void F1LocalVersionUsesOnlyVerifiedProductMetadata()
    {
        using var temp = new TemporaryDirectory();
        temp.CreateFile("linux/start.sh", "launcher");
        temp.CreateFile("linux/support/gog_com.shlib", "support");
        temp.CreateDirectory("linux", "game");
        temp.CreateFile("linux/gameinfo", "Hand of Fate 2\n1.9.11\n123456\nen-US\n12345\n12345\n");
        Assert.Equal("1.9.11", GogInstallDirectorySafety.ReadInstalledVersion(temp.GetPath("linux"), "12345", GogInstallPlatform.Linux));
        Assert.Null(GogInstallDirectorySafety.ReadInstalledVersion(temp.GetPath("linux"), "99999", GogInstallPlatform.Linux));
        temp.CreateFile("windows/goggame-12345.info", """{"gameId":"12345","version":"1.0","buildId":"42"}""");
        Assert.Equal("1.0", GogInstallDirectorySafety.ReadInstalledVersion(temp.GetPath("windows"), "12345", GogInstallPlatform.Windows));
        temp.CreateFile("windows/goggame-12345.info", """{"gameId":"12345","buildId":"42"}""");
        Assert.Null(GogInstallDirectorySafety.ReadInstalledVersion(temp.GetPath("windows"), "12345", GogInstallPlatform.Windows));
    }

    [Fact]
    public void Assess_UserHome_ReturnsDangerousPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrWhiteSpace(home));

        var assessment = GogInstallDirectorySafety.Assess(
            home,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.DangerousPath, assessment.Status);
    }

    [Theory]
    [MemberData(nameof(RetromindRootPaths))]
    public void Assess_RetromindRoot_ReturnsDangerousPath(string installPath)
    {
        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.DangerousPath, assessment.Status);
    }

    [Fact]
    public void Assess_MissingDirectory_ReturnsNewDirectory()
    {
        using var temp = new TemporaryDirectory();
        var missingPath = temp.GetPath("new-install");

        var assessment = GogInstallDirectorySafety.Assess(
            missingPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.NewDirectory, assessment.Status);
        Assert.True(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_EmptyDirectory_ReturnsEmptyDirectory()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("empty-install");

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.EmptyDirectory, assessment.Status);
        Assert.True(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_NonEmptyDirectoryWithoutMarker_ReturnsUnownedAndPreservesContents()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("unowned-install");
        var sentinelPath = temp.CreateFile("unowned-install/sentinel.txt", "keep me");

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.UnownedDirectory, assessment.Status);
        Assert.False(assessment.IsAllowed);
        Assert.Equal("keep me", File.ReadAllText(sentinelPath));
    }

    [Fact]
    public void Assess_MatchingMarker_ReturnsOwnedDirectory()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("owned-install");
        var item = CreateGogItem();
        GogInstallDirectorySafety.WriteMarker(installPath, item);
        temp.CreateFile("owned-install/game.bin");

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            item,
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.OwnedDirectory, assessment.Status);
        Assert.True(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_MarkerForDifferentMediaItem_ReturnsUnownedDirectory()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("wrong-item-install");
        GogInstallDirectorySafety.WriteMarker(installPath, CreateGogItem(mediaItemId: "other-item"));

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(mediaItemId: "expected-item"),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.UnownedDirectory, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_MarkerForDifferentStoreGame_ReturnsUnownedDirectory()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("wrong-game-install");
        GogInstallDirectorySafety.WriteMarker(installPath, CreateGogItem(storeGameId: "other-game"));

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(storeGameId: "expected-game"),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.UnownedDirectory, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_CorruptMarker_ReturnsUnownedDirectory()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("corrupt-marker-install");
        temp.CreateFile(
            $"corrupt-marker-install/{GogInstallDirectorySafety.MarkerFileName}",
            "not valid json");

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.UnownedDirectory, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_SymbolicLinkAsInstallDirectory_ReturnsSymbolicLink()
    {
        using var temp = new TemporaryDirectory();
        var targetPath = temp.CreateDirectory("real-install");
        var linkPath = temp.GetPath("linked-install");
        Directory.CreateSymbolicLink(linkPath, targetPath);

        var assessment = GogInstallDirectorySafety.Assess(
            linkPath,
            CreateGogItem(),
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.SymbolicLink, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_SymbolicLinkInAncestorPath_ReturnsSymbolicLink()
    {
        using var pathTemp = new TemporaryDirectory();
        using var targetTemp = new TemporaryDirectory();
        var targetPath = targetTemp.CreateDirectory("real-parent", "install");
        var linkPath = pathTemp.GetPath("linked-parent");
        Directory.CreateSymbolicLink(linkPath, targetTemp.GetPath("real-parent"));

        var assessment = GogInstallDirectorySafety.Assess(
            Path.Combine(linkPath, "install"),
            CreateGogItem(),
            rejectSymbolicLinks: false);

        Assert.True(Directory.Exists(targetPath));
        Assert.Equal(GogInstallDirectoryStatus.SymbolicLink, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void Assess_NestedSymbolicLink_ReturnsSymbolicLinkAndDoesNotTouchExternalTarget()
    {
        using var installTemp = new TemporaryDirectory();
        using var externalTemp = new TemporaryDirectory();
        var installPath = installTemp.CreateDirectory("owned-install");
        var item = CreateGogItem();
        GogInstallDirectorySafety.WriteMarker(installPath, item);
        var externalSentinel = externalTemp.CreateFile("outside.txt", "outside remains");
        Directory.CreateSymbolicLink(
            installTemp.GetPath("owned-install/external-link"),
            externalTemp.RootPath);

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            item,
            rejectSymbolicLinks: true);

        Assert.Equal(GogInstallDirectoryStatus.SymbolicLink, assessment.Status);
        Assert.False(assessment.IsAllowed);
        Assert.Equal("outside remains", File.ReadAllText(externalSentinel));
    }

    [Fact]
    public void CanAdoptLegacyInstall_MatchingGogMetadataAndLaunchFile_ReturnsTrue()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("legacy-install");
        var launchPath = temp.CreateFile("legacy-install/bin/game.exe");
        temp.CreateFile(
            "legacy-install/goggame-12345.info",
            """{"gameId":"12345","name":"Test game"}""");
        var item = CreateGogItemWithLaunchFile(launchPath, "12345");

        var result = GogInstallDirectorySafety.CanAdoptLegacyInstall(
            installPath,
            item,
            "12345");

        Assert.True(result);
        Assert.False(File.Exists(Path.Combine(installPath, GogInstallDirectorySafety.MarkerFileName)));
    }

    [Fact]
    public void CanAdoptLegacyInstall_NativeLinuxLayout_ReturnsTrue()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("legacy-linux-install");
        var launchPath = temp.CreateFile("legacy-linux-install/start.sh", "#!/bin/sh");
        temp.CreateFile(
            "legacy-linux-install/game/goggame-12345.info",
            """{"gameId":"12345","name":"Test game"}""");
        var item = CreateGogItemWithLaunchFile(launchPath, "12345");

        var result = GogInstallDirectorySafety.CanAdoptLegacyInstall(
            installPath,
            item,
            "12345");

        Assert.True(result);
    }

    [Theory]
    [InlineData(true, "1938069609", "1938069609", true)]
    [InlineData(false, "1938069609", "1938069609", false)]
    [InlineData(true, "1938069609", "9999999999", false)]
    [InlineData(true, "9999999999", "1938069609", false)]
    public void CanAdoptLegacyInstall_RecognizesMatchingNativeGogGameInfo(
        bool hasGogSupport, string firstId, string secondId, bool expected)
    {
        using var temp = new TemporaryDirectory();
        const string product = "1938069609";
        var installPath = temp.CreateDirectory("Cryptark");
        var launchPath = temp.CreateFile("Cryptark/start.sh", "#!/bin/sh");
        temp.CreateDirectory("Cryptark/game");
        if (hasGogSupport)
            temp.CreateFile("Cryptark/support/gog_com.shlib");
        temp.CreateFile("Cryptark/gameinfo", $"Cryptark\n1.23\n22933\nen-US\n{firstId}\n{secondId}\n664329664\n");
        var item = CreateGogItemWithLaunchFile(launchPath, product);

        Assert.Equal(expected, GogInstallDirectorySafety.CanAdoptLegacyInstall(installPath, item, product));
        Assert.False(File.Exists(Path.Combine(installPath, GogInstallDirectorySafety.MarkerFileName)));
    }

    [Fact]
    public void CanAdoptLegacyInstall_NestedMetadataWithoutLinuxLauncher_ReturnsFalse()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("unrelated-layout");
        var launchPath = temp.CreateFile("unrelated-layout/game/game.bin");
        temp.CreateFile(
            "unrelated-layout/game/goggame-12345.info",
            """{"gameId":"12345","name":"Test game"}""");
        var item = CreateGogItemWithLaunchFile(launchPath, "12345");

        var result = GogInstallDirectorySafety.CanAdoptLegacyInstall(
            installPath,
            item,
            "12345");

        Assert.False(result);
    }

    [Fact]
    public void CanAdoptLegacyInstall_DifferentGogGameId_ReturnsFalse()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("legacy-install");
        var launchPath = temp.CreateFile("legacy-install/game.exe");
        temp.CreateFile(
            "legacy-install/goggame-99999.info",
            """{"gameId":"99999","name":"Other game"}""");
        var item = CreateGogItemWithLaunchFile(launchPath, "12345");

        var result = GogInstallDirectorySafety.CanAdoptLegacyInstall(
            installPath,
            item,
            "12345");

        Assert.False(result);
    }

    [Fact]
    public void CanAdoptLegacyInstall_LaunchFileOutsideDirectory_ReturnsFalse()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("legacy-install");
        var launchPath = temp.CreateFile("other/game.exe");
        temp.CreateFile(
            "legacy-install/goggame-12345.info",
            """{"gameId":"12345","name":"Test game"}""");
        var item = CreateGogItemWithLaunchFile(launchPath, "12345");

        var result = GogInstallDirectorySafety.CanAdoptLegacyInstall(
            installPath,
            item,
            "12345");

        Assert.False(result);
    }

    [Fact]
    public void CanAdoptLegacyInstall_PreExistingRetromindMarker_ReturnsFalse()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("legacy-install");
        var launchPath = temp.CreateFile("legacy-install/game.exe");
        temp.CreateFile(
            "legacy-install/goggame-12345.info",
            """{"gameId":"12345","name":"Test game"}""");
        GogInstallDirectorySafety.WriteMarker(
            installPath,
            CreateGogItem(mediaItemId: "another-item", storeGameId: "12345"));
        var item = CreateGogItemWithLaunchFile(launchPath, "12345");

        var result = GogInstallDirectorySafety.CanAdoptLegacyInstall(
            installPath,
            item,
            "12345");

        Assert.False(result);
    }

    public static TheoryData<string> RetromindRootPaths => new()
    {
        AppPaths.DataRoot,
        AppPaths.LibraryRoot
    };

    private static MediaItem CreateGogItem(
        string mediaItemId = "expected-item",
        string storeGameId = "expected-game")
    {
        var item = new MediaItem
        {
            Id = mediaItemId,
            Title = "Test game"
        };
        item.CustomFields["Store.GameId"] = storeGameId;
        return item;
    }

    private static MediaItem CreateGogItemWithLaunchFile(string launchPath, string storeGameId)
    {
        var item = CreateGogItem(storeGameId: storeGameId);
        item.Files =
        [
            new MediaFileRef
            {
                Kind = MediaFileKind.Absolute,
                Path = launchPath,
                Index = 1
            }
        ];
        return item;
    }
}
