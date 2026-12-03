using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class MediaDataServicePortabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedPortableLibrary_ResolvesAgainstNewRootAfterMove(bool incompleteDlc)
    {
        using var firstRoot = new TemporaryDirectory();
        using var secondRoot = new TemporaryDirectory();
        var relativeLaunchPath = Path.Combine("Library", "Games", "Portable Game", "game.exe");
        var relativeWorkingDirectory = Path.Combine("Library", "Games", "Portable Game");
        var relativeAssetPath = Path.Combine("Library", "Games", "Portable Game", "Cover", "cover.png");
        var relativePrefixPath = Path.Combine("Prefixes", "Portable_Game");

        using (UseDataRoot(firstRoot.RootPath))
        {
            var item = new MediaItem
            {
                Title = "Portable Game",
                GameSystemId = "nintendo.game-boy-advance",
                RetroAchievementsGame = new RetroAchievementsGameIdentity
                {
                    GameId = 123,
                    ConsoleId = 5,
                    GameSystemId = "nintendo.game-boy-advance",
                    Hash = "25f9e794323b453885f5181f1b624d0b",
                    Title = "Portable Game"
                },
                GogDlcInstallations =
                [
                    new GogDlcInstallationState
                    {
                        ProductId = "1234567890",
                        Title = "Portable Expansion",
                        Platform = "windows",
                        Incomplete = incompleteDlc,
                        InstalledVersion = "1.2.3",
                        InstalledInstallerSignature = "signature"
                    }
                ],
                Files =
                [
                    new MediaFileRef
                    {
                        Kind = MediaFileKind.LibraryRelative,
                        Path = relativeLaunchPath
                    }
                ],
                WorkingDirectory = relativeWorkingDirectory,
                PrefixPath = relativePrefixPath,
                Assets = new ObservableCollection<MediaAsset>
                {
                    new()
                    {
                        Type = AssetType.Cover,
                        RelativePath = relativeAssetPath
                    }
                }
            };
            item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] =
                Path.Combine("Library", "Games", "Portable Game");
            var node = new MediaNode
            {
                Name = "Portable Node",
                GameSystemId = "nintendo.snes",
                ThemePath = Path.Combine("Themes", "Default", "theme.axaml")
            };
            node.Items.Add(item);

            var service = new MediaDataService();
            var roots = new ObservableCollection<MediaNode> { node };
            var snapshot = service.CreateSnapshot(roots);
            item.GogDlcInstallations![0].Title = "Changed after snapshot";
            item.GogDlcInstallations![0].Incomplete = !incompleteDlc;
            var json = service.Serialize(snapshot);
            await service.SaveJsonAsync(json);
        }

        File.Copy(
            firstRoot.GetPath("retromind_tree.json"),
            secondRoot.GetPath("retromind_tree.json"));

        using (UseDataRoot(secondRoot.RootPath))
        {
            var loadedRoots = await new MediaDataService().LoadAsync();
            var loadedNode = Assert.Single(loadedRoots);
            var loadedItem = Assert.Single(loadedNode.Items);
            var loadedAsset = Assert.Single(loadedItem.Assets);

            Assert.Equal(secondRoot.GetPath(relativeLaunchPath), loadedItem.GetPrimaryLaunchPath());
            Assert.Equal(
                secondRoot.GetPath(relativeWorkingDirectory),
                AppPaths.ResolveDataPath(loadedItem.WorkingDirectory!));
            Assert.Equal(
                secondRoot.GetPath("Library", relativePrefixPath),
                Path.GetFullPath(Path.Combine(AppPaths.LibraryRoot, loadedItem.PrefixPath!)));
            Assert.Equal(secondRoot.GetPath(relativeAssetPath), loadedAsset.AbsolutePath);
            Assert.Equal("nintendo.snes", loadedNode.GameSystemId);
            Assert.Equal("nintendo.game-boy-advance", loadedItem.GameSystemId);
            Assert.NotNull(loadedItem.RetroAchievementsGame);
            Assert.Equal(123, loadedItem.RetroAchievementsGame.GameId);
            Assert.Equal(5u, loadedItem.RetroAchievementsGame.ConsoleId);
            Assert.Equal(
                "25f9e794323b453885f5181f1b624d0b",
                loadedItem.RetroAchievementsGame.Hash);
            var installedDlc = Assert.Single(loadedItem.GogDlcInstallations!);
            Assert.Equal("1234567890", installedDlc.ProductId);
            Assert.Equal("Portable Expansion", installedDlc.Title);
            Assert.Equal("windows", installedDlc.Platform);
            Assert.Equal(incompleteDlc, installedDlc.Incomplete);
            Assert.Equal("1.2.3", installedDlc.InstalledVersion);
            Assert.Equal("signature", installedDlc.InstalledInstallerSignature);
            Assert.True(GogInstallPathHelper.TryResolveStoredPath(
                loadedItem.CustomFields[CustomFieldKeyHelper.StoreInstallPath],
                out var resolvedInstallPath));
            Assert.Equal(secondRoot.GetPath("Library", "Games", "Portable Game"), resolvedInstallPath);
            Assert.Equal(
                secondRoot.GetPath("Themes", "Default", "theme.axaml"),
                AppPaths.ResolveDataPathInsideRootOrEmpty(loadedNode.ThemePath));
        }
    }

    private static EnvironmentVariableScope UseDataRoot(string rootPath)
        => new(
            ("APPIMAGE", Path.Combine(rootPath, "Retromind.AppImage")),
            ("APPDIR", null));
}
