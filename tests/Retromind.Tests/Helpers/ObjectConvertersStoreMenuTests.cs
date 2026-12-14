using System.Globalization;
using Avalonia.Data.Converters;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Tests.TestInfrastructure;
using RetromindObjectConverters = Retromind.Helpers.ObjectConverters;

namespace Retromind.Tests.Helpers;

public sealed class ObjectConvertersStoreMenuTests
{
    [Fact]
    public void StorelessItem_OffersStoreLinksWithoutSwitchActions()
    {
        var item = new MediaItem("Storeless game");

        Assert.True(Convert(RetromindObjectConverters.StoreMenuVisible, item));
        Assert.True(Convert(RetromindObjectConverters.StoreLinkGogMenuVisible, item));
        Assert.True(Convert(RetromindObjectConverters.StoreLinkEpicMenuVisible, item));
        Assert.True(Convert(RetromindObjectConverters.StoreLinkItchMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.StoreSwitchToGogMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.StoreSwitchToEpicMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.StoreSwitchToItchMenuVisible, item));
    }

    [Fact]
    public void LinkedItems_OfferTheOtherStoresAsSwitchTargets()
    {
        var gogItem = CreateStoreItem(StoreProviderIds.Gog, "gog-id");
        var epicItem = CreateStoreItem(StoreProviderIds.Epic, "epic-id");
        var itchItem = CreateStoreItem(StoreProviderIds.Itch, "123");

        Assert.True(Convert(RetromindObjectConverters.StoreSwitchToEpicMenuVisible, gogItem));
        Assert.False(Convert(RetromindObjectConverters.StoreSwitchToGogMenuVisible, gogItem));
        Assert.True(Convert(RetromindObjectConverters.StoreSwitchToGogMenuVisible, epicItem));
        Assert.False(Convert(RetromindObjectConverters.StoreSwitchToEpicMenuVisible, epicItem));
        Assert.True(Convert(RetromindObjectConverters.StoreSwitchToItchMenuVisible, gogItem));
        Assert.True(Convert(RetromindObjectConverters.StoreSwitchToItchMenuVisible, epicItem));
        Assert.True(Convert(RetromindObjectConverters.StoreSwitchToGogMenuVisible, itchItem));
        Assert.True(Convert(RetromindObjectConverters.StoreSwitchToEpicMenuVisible, itchItem));
        Assert.False(Convert(RetromindObjectConverters.StoreSwitchToItchMenuVisible, itchItem));
        Assert.False(Convert(RetromindObjectConverters.StoreLinkItchMenuVisible, gogItem));
    }

    [Fact]
    public void InstallationReadyBadge_RequiresTheQueuedGogItem()
    {
        var item = CreateStoreItem(StoreProviderIds.Gog, "gog-id");
        var pending = new HashSet<(string, string?)> { (item.Id, "gog-id") };
        var converter = RetromindObjectConverters.GogInstallationReadyBadgeVisible;

        bool IsBadgeVisible() => (bool)converter.Convert([item, pending], typeof(bool), null, CultureInfo.InvariantCulture)!;

        Assert.True(IsBadgeVisible());
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "another-gog-id";
        Assert.False(IsBadgeVisible());
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Epic;
        pending.Add((item.Id, null));
        Assert.False(IsBadgeVisible());
    }

    [Fact]
    public void LegacyHeroicItem_OffersEpicMigrationAndGogSwitch()
    {
        var item = new MediaItem("Legacy Heroic game")
        {
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = "heroic",
                    Index = 1
                }
            ],
            LauncherArgs = "epic://ExampleGame"
        };

        Assert.True(Convert(RetromindObjectConverters.StoreMenuVisible, item));
        Assert.True(Convert(RetromindObjectConverters.StoreLinkEpicMenuVisible, item));
        Assert.True(Convert(RetromindObjectConverters.StoreSwitchToGogMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.StoreInstallMenuVisible, item));
    }

    [Fact]
    public void SteamItem_DoesNotShowManagedStoreMenu()
    {
        var item = CreateStoreItem(StoreProviderIds.Steam, "123");

        Assert.False(Convert(RetromindObjectConverters.StoreMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.StoreLinkItchMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.StoreSwitchToItchMenuVisible, item));
    }

    [Fact]
    public void ExternallyManagedEpicItem_OffersRetromindInstallation()
    {
        using var temp = new TemporaryDirectory();
        var item = CreateStoreItem(StoreProviderIds.Epic, "ExampleGame");
        item.Files =
        [
            new MediaFileRef
            {
                Kind = MediaFileKind.Absolute,
                Path = temp.CreateFile("Game.exe"),
                Index = 1
            }
        ];

        Assert.True(Convert(RetromindObjectConverters.StoreInstallMenuVisible, item));
    }

    [Fact]
    public void InterruptedGogReinstall_OffersInstallWhilePreservingManagedDirectory()
    {
        using var temp = new TemporaryDirectory();
        var item = CreateStoreItem(StoreProviderIds.Gog, "gog-id");
        var executable = temp.CreateFile("managed-game/Game.exe");
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = temp.GetPath("managed-game");
        item.Files =
        [
            new MediaFileRef { Kind = MediaFileKind.Absolute, Path = executable, Index = 1 }
        ];
        temp.CreateFile("managed-game/.retromind-gog-installers/setup.exe");

        Assert.False(GogMediaItemStateHelper.ShouldOfferInstall(item));
        Assert.False(Convert(RetromindObjectConverters.StoreInstallMenuVisible, item));
        Assert.True(Convert(RetromindObjectConverters.GogInstalledMenuVisible, item));

        // A clean reinstall removes the old executable, but keeps downloaded installers
        // and the stored install/launch paths when the replacement installer is cancelled.
        File.Delete(executable);

        Assert.True(GogMediaItemStateHelper.ShouldOfferInstall(item));
        Assert.True(GogMediaItemStateHelper.CanInstallWithRetromind(item));
        Assert.True(Convert(RetromindObjectConverters.StoreInstallMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.GogInstalledMenuVisible, item));
        Assert.False(Convert(RetromindObjectConverters.GogUpdateCheckMenuVisible, item));
        Assert.True(Convert(RetromindObjectConverters.GogUninstallMenuVisible, item));
        Assert.True(File.Exists(temp.GetPath("managed-game", ".retromind-gog-installers", "setup.exe")));
    }

    private static MediaItem CreateStoreItem(string providerId, string gameId)
    {
        var item = new MediaItem("Store game");
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = providerId;
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = gameId;
        return item;
    }

    private static bool Convert(IValueConverter converter, MediaItem item) =>
        Assert.IsType<bool>(converter.Convert(
            item,
            typeof(bool),
            parameter: null,
            CultureInfo.InvariantCulture));
}
