using System.Globalization;
using System.Reflection;
using Avalonia.Controls;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.RetroAchievements;
using Retromind.Services.SteamAchievements;
using Retromind.Services.Stores.Gog.Achievements;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed class BigModeSystemMenuHintTests
{
    [Theory]
    [InlineData("de", "itch.io-Spiel deinstallieren")]
    [InlineData("en", "Uninstall itch.io game")]
    public async Task ItchUninstallActionUsesSelectedInstalledGame(string culture, string title) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var previous = Strings.Culture;
            try
            {
                Strings.Culture = CultureInfo.GetCultureInfo(culture);
                var game = new MediaItem("Installed game");
                game.CustomFields[CustomFieldKeyHelper.StoreProviderId] = Retromind.Models.Stores.StoreProviderIds.Itch;
                game.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
                game.CustomFields[CustomFieldKeyHelper.StoreInstallationReceipt] = Guid.NewGuid().ToString("N");
                using var fixture = new BigModeNavigationFixture([new MediaNode("Library") { Items = [game] }]);
                fixture.Session.ActivateSelected();
                fixture.Call("InitializeSystemMenu");
                MediaItem? asked = null;
                fixture.Set("<RequestItchUninstall>k__BackingField", (Func<MediaItem?, Task>)(selected =>
                {
                    asked = selected;
                    return Task.CompletedTask;
                }));

                fixture.Vm.ToggleSystemMenu();
                var action = Assert.Single(fixture.Vm.SystemMenuEntries, entry => entry.Kind == BigModeSystemMenuEntryKind.ItchUninstall);
                Assert.Equal(title, action.Title);
                fixture.Vm.SelectedSystemMenuEntry = action;
                fixture.Vm.ActivateSystemMenuSelection();
                Assert.Same(game, asked);
                Assert.False(fixture.Vm.IsSystemMenuOpen);

                DesktopItchWorkflow.ApplyUninstalledState(game, "-");
                fixture.Vm.ToggleSystemMenu();
                Assert.DoesNotContain(fixture.Vm.SystemMenuEntries, entry => entry.Kind == BigModeSystemMenuEntryKind.ItchUninstall);
            }
            finally { Strings.Culture = previous; }
        });

    [Theory]
    [InlineData("de", "Start / F10 → Systemmenü")]
    [InlineData("en", "Start / F10 → System menu")]
    public async Task DefaultHint_UsesCompactNamesAndLocalizedAction(string culture, string expected) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var previous = Strings.Culture;
            try
            {
                Strings.Culture = CultureInfo.GetCultureInfo(culture);
                using var fixture = new BigModeNavigationFixture([]);
                Assert.Equal(expected, fixture.Vm.SystemMenuHintText);
            }
            finally { Strings.Culture = previous; }
        });

    [Theory]
    [InlineData(ControllerButton.Back, "F9", "Select / F9 → Systemmenü")]
    [InlineData(ControllerButton.South, "Escape", "A / Esc → Systemmenü")]
    [InlineData(ControllerButton.RightShoulder, "PageDown", "R1 / Bild ↓ → Systemmenü")]
    [InlineData(ControllerButton.Touchpad, "Home", "Touchpad-Klick / Pos1 → Systemmenü")]
    [InlineData(ControllerButton.Paddle1, "f12", "Paddle 1 / F12 → Systemmenü")]
    [InlineData(ControllerButton.LeftStick, "invalid", "L3 / F10 → Systemmenü")]
    [InlineData(ControllerButton.Unassigned, "F9", "F9 → Systemmenü")]
    [InlineData(ControllerButton.Touchpad, "Unassigned", "Touchpad-Klick → Systemmenü")]
    [InlineData(ControllerButton.Unassigned, "Unassigned", "")]
    public async Task RemappedHint_ReadsCurrentAssignmentsInsteadOfCachingDefaults(
        ControllerButton button, string key, string expected) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var previous = Strings.Culture;
            try
            {
                Strings.Culture = CultureInfo.GetCultureInfo("de");
                using var fixture = new BigModeNavigationFixture([]);
                Assert.Equal("Start / F10 → Systemmenü", fixture.Vm.SystemMenuHintText);
                fixture.Settings.ControllerBindings.SystemMenu = button;
                fixture.Settings.KeyboardBindings.SystemMenu = key;
                Assert.Equal(expected, fixture.Vm.SystemMenuHintText);
            }
            finally { Strings.Culture = previous; }
        });

    [Fact]
    public async Task ControllerOverview_KeepsDetailedPlatformAliases() =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var previous = Strings.Culture;
            try
            {
                Strings.Culture = CultureInfo.GetCultureInfo("de");
                using var fixture = new BigModeNavigationFixture([]);
                fixture.Call("RebuildControllerBindingOverview");
                var entry = Assert.Single(fixture.Vm.ControllerBindingOverview,
                    entry => entry.Action == fixture.Vm.SystemMenuTitle);
                Assert.Equal("Start / Menü / Options / F10", entry.Input);
                Assert.Equal("Start / F10 → Systemmenü", fixture.Vm.SystemMenuHintText);
            }
            finally { Strings.Culture = previous; }
        });

    [Theory]
    [InlineData("de", "Springen", "Ergebnisse", "Unbelegt")]
    [InlineData("en", "Jump", "results", "Unassigned")]
    public async Task MenuHomeAndOverlayHintsFollowRemappingAndRefreshTheOpenSearch(
        string culture, string jump, string results, string unassigned) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var previous = Strings.Culture;
            try
            {
                Strings.Culture = CultureInfo.GetCultureInfo(culture);
                using var fixture = new BigModeNavigationFixture([]);
                var vm = fixture.Vm;
                var keys = fixture.Settings.KeyboardBindings;
                var controller = fixture.Settings.ControllerBindings;
                keys.NavigateUp = "F1"; keys.NavigateDown = "F2"; keys.NavigateLeft = "F3"; keys.NavigateRight = "F4";
                keys.Select = "F13"; keys.AlternateSelect = "F14";
                keys.Home = "F6"; keys.Back = "F7"; keys.Details = "F8"; keys.Alphabet = "F9";
                keys.ExitBigMode = "F12";
                keys.PreviousPage = "F19"; keys.NextPage = "F20";
                controller.Select = ControllerButton.Touchpad;
                controller.Home = ControllerButton.Unassigned;
                controller.Details = ControllerButton.Unassigned;
                controller.SessionStopFirst = ControllerButton.Paddle3;
                controller.SessionStopSecond = ControllerButton.Paddle4;
                fixture.Call("RebuildControllerBindingOverview");

                var backLabel = Strings.ResourceManager.GetString("Settings_ControllerBack", Strings.Culture);
                var exitLabel = Strings.ResourceManager.GetString("Settings_ControllerExitBigMode", Strings.Culture);
                var back = Assert.Single(vm.ControllerBindingOverview, row => row.Action == backLabel);
                var exit = Assert.Single(vm.ControllerBindingOverview, row => row.Action == exitLabel);
                Assert.Contains("F7", back.Input);
                Assert.DoesNotContain("F12", back.Input);
                Assert.Contains("F12", exit.Input);
                Assert.DoesNotContain("F7", exit.Input);
                Assert.Contains("F13 / F14", vm.LibrarySelectionHintText);
                Assert.Contains("F13 / F14", vm.HomeHintText);
                Assert.Contains("F6", vm.HomeHintText);
                Assert.Contains("F13 / F14", vm.SystemMenuControlsText);
                Assert.Contains("F7", vm.SystemMenuControlsText);
                vm.SystemMenuPage = BigModeSystemMenuPage.ControllerBindings;
                Assert.Contains("F13 / F14", vm.SystemMenuControlsText);
                Assert.Contains("F7", vm.SystemMenuControlsText);
                Assert.DoesNotContain("F1", vm.SystemMenuControlsText.Split(" / "));
                vm.SystemMenuPage = BigModeSystemMenuPage.Main;
                Assert.Contains($"F13 / F14 · {jump}", vm.AlphabetControlsText);
                Assert.Contains("F1 / F2 / F3 / F4", vm.AlphabetControlsText);
                Assert.Contains("F9", vm.AlphabetControlsText);
                Assert.Contains("F19", vm.AchievementsOverlayControlsText);
                Assert.Contains("F20", vm.AchievementsOverlayControlsText);
                Assert.StartsWith("F8 ·", vm.AchievementsOverlayHintText);
                Assert.DoesNotContain(unassigned, vm.HomeHintText);
                var stop = vm.ControllerBindingOverview[^1];
                Assert.Equal("Paddle 3 + Paddle 4", stop.Input);
                controller.SessionStopSecond = ControllerButton.Unassigned;
                fixture.Call("RebuildControllerBindingOverview");
                Assert.Equal(unassigned, vm.ControllerBindingOverview[^1].Input);

                Assert.True(vm.OpenSearch());
                Assert.Contains($"F13 / F14: {results}", vm.Search!.ControlsText);
                Assert.Contains("F1 / F2 / F3 / F4", vm.Search.ControlsText);
                Assert.Contains("F7", vm.Search.ControlsText);
                Assert.DoesNotContain(unassigned, vm.Search.ControlsText);

                var notifications = new List<string?>();
                vm.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
                keys.Select = "F15";
                keys.AlternateSelect = "Unassigned";
                keys.NavigateUp = "W"; // A printable key belongs to the text box while typing.
                vm.RefreshControlHints();
                Assert.Contains(nameof(BigModeViewModel.HomeHintText), notifications);
                Assert.DoesNotContain("F13", vm.Search.ControlsText);
                Assert.DoesNotContain("F14", vm.Search.ControlsText);
                Assert.Contains($"F15: {results}", vm.Search.ControlsText);
                vm.Search.FocusResults();
                Assert.Contains("W / F2 / F3 / F4", vm.Search.ControlsText);
                Assert.DoesNotContain($"Tab / F15: {results}", vm.Search.ControlsText);
            }
            finally { Strings.Culture = previous; }
        });

    [Theory]
    [InlineData("RetroAchievements")]
    [InlineData("Steam")]
    [InlineData("Gog")]
    public async Task HostFallbackTracksAvailabilityAndEachIndependentThemeOption(string providerName) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var fixture = new BigModeNavigationFixture([]);
            fixture.Call("InitializeRetroAchievementsOverlay");
            var vm = fixture.Vm;
            ManagedCursorFactory.EnsureRegistered();
            var host = new BigModeHostView { DataContext = vm };
            var menu = host.FindControl<Border>("SystemMenuHint")!;
            var achievements = host.FindControl<Border>("AchievementsHint")!;
            try
            {
                Install(false, false);
                Assert.True(menu.IsVisible);
                Assert.False(achievements.IsVisible);

                var progress = vm.RetroAchievementsProgress;
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var type = progress.GetType();
                var provider = type.GetField("_activeProvider", flags)!;
                provider.SetValue(progress, Enum.Parse(provider.FieldType, providerName));
                type.GetField("_isEligible", flags)!.SetValue(progress, true);
                var now = DateTimeOffset.UtcNow;
                (string Field, object Snapshot) state = providerName switch
                {
                    "Steam" => ("_steamSnapshot", new SteamProgressSnapshot(new() { Achievements = [new()] }, now, false)),
                    "Gog" => ("_gogSnapshot", new GogProgressSnapshot(new() { Achievements = [new()] }, now, false)),
                    _ => ("_snapshot", new RetroAchievementsProgressSnapshot(new() { AchievementCount = 1 }, now, false))
                };
                type.GetField(state.Field, flags)!.SetValue(progress, state.Snapshot);
                type.GetProperty(nameof(progress.AchievementItems))!.SetValue(progress,
                    new[] { new RetroAchievementsAchievementItemViewModel(new RetroAchievementsAchievement()) });
                Assert.True(achievements.IsVisible);
                Assert.Contains(vm.AchievementsOverlayHintText, vm.LibraryMenuHintsText);

                Install(true, false);  // Older external theme with its own menu hint.
                Assert.False(menu.IsVisible);
                Assert.True(achievements.IsVisible);
                Install(false, true);
                Assert.True(menu.IsVisible);
                Assert.False(achievements.IsVisible);
                Install(true, true);
                Assert.False(menu.IsVisible);
                Assert.False(achievements.IsVisible);
                Install(false, false);
                vm.IsHomeActive = true;
                Assert.False(menu.IsVisible);
                Assert.False(achievements.IsVisible);
                vm.IsHomeActive = false;
                vm.IsAchievementsOverlayOpen = true;
                Assert.False(menu.IsVisible);
                Assert.False(achievements.IsVisible);
                Assert.Empty(vm.LibraryMenuHintsText);
                vm.IsAchievementsOverlayOpen = false;
                Assert.True(menu.IsVisible);
                Assert.True(achievements.IsVisible);

                type.GetProperty(nameof(progress.AchievementItems))!.SetValue(progress,
                    Array.Empty<RetroAchievementsAchievementItemViewModel>());
                Assert.False(achievements.IsVisible);
            }
            finally
            {
                host.RetireThemeContent();
                host.DataContext = null;
            }

            void Install(bool system, bool achievement)
            {
                var root = new Border();
                NameScope.SetNameScope(root, new NameScope());
                ThemeProperties.SetProvidesSystemMenuHint(root, system);
                ThemeProperties.SetProvidesAchievementsHint(root, achievement);
                host.SetThemeContent(root, new Theme(root, new ThemeSounds(), AppContext.BaseDirectory));
            }
        });
}
