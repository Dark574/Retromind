using Avalonia.Controls;
using Avalonia.Input;
using Retromind.Extensions;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Silk.NET.SDL;

namespace Retromind.Tests.ViewModels;

public sealed class BigModeStartupAndBackTests
{
    [Theory]
    [InlineData(true, true, true, NavigationPresentation.MixedEntries)]
    [InlineData(true, false, false, NavigationPresentation.LegacySeparate)]
    [InlineData(false, true, true, NavigationPresentation.MixedEntries)]
    [InlineData(false, false, false, NavigationPresentation.MediaItemsOnly)]
    public async Task Startup_UsesTheConfiguredCursorAndHomePolicy(
        bool restore, bool hasBookmark, bool startOnHome, NavigationPresentation presentation) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var item = new MediaItem("Bookmark item");
            var desktopItem = new MediaItem("Desktop item");
            var child = new MediaNode("Child") { Items = [item] };
            var savedRoot = new MediaNode("Saved root") { Children = [child] };
            var desktopRoot = new MediaNode("Desktop root") { Items = [desktopItem] };
            var hiddenRoot = new MediaNode("Protected") { Items = [new MediaItem("Hidden") { IsProtected = true }] };
            var settings = new AppSettings
            {
                RestoreBigModeNavigationOnStartup = restore,
                LastSelectedNodeId = desktopRoot.Id,
                LastSelectedMediaId = desktopItem.Id,
                BigModeNavigation = hasBookmark ? new()
                {
                    EnteredNodeIds = [savedRoot.Id, child.Id], SelectedMediaId = item.Id
                } : null
            };
            using var fixture = new BigModeNavigationFixture([savedRoot, desktopRoot, hiddenRoot], presentation,
                parentalFilter: true, home: true, settings: settings, startOnHome: startOnHome);

            Assert.True(fixture.Vm.SupportsHome);
            Assert.Equal(restore && startOnHome, fixture.Vm.IsHomeActive);
            if (restore)
            {
                Assert.Same(hasBookmark ? child : desktopRoot, fixture.Vm.CurrentNode);
                Assert.Same(hasBookmark ? item : desktopItem,
                    Assert.IsType<BigModeMediaNavigationEntry>(fixture.Session.Current.SelectedEntry).Item);
            }
            else
            {
                Assert.Null(fixture.Vm.CurrentNode);
                Assert.Null(fixture.Vm.ThemeContextNode);
                Assert.Equal(new[] { savedRoot.Id, desktopRoot.Id }, fixture.Vm.NavigationEntries.Select(entry => entry.Key.Id));
                Assert.Same(savedRoot, fixture.Vm.SelectedCategory);
            }
        });

    [Fact]
    public async Task OptOut_PreservesTheBookmarkThroughDesktopSelectionsAndBigModeExit()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var previousItem = new MediaItem("Previous item");
            var previous = new MediaNode("Previous category") { Items = [previousItem] };
            var sessionItem = new MediaItem("Session item");
            var first = new MediaNode("First category") { Items = [sessionItem] };
            var bookmark = new BigModeNavigationBookmark { EnteredNodeIds = [previous.Id], SelectedMediaId = previousItem.Id };
            var settings = new AppSettings
            {
                RestoreBigModeNavigationOnStartup = false,
                BigModeNavigation = bookmark,
                LastBigModeNavigationPath = [previous.Id],
                LastBigModeSelectedNodeId = previousItem.Id,
                LastBigModeWasItemView = true
            };

            BigModeNavigationPersistence.RecordDesktopSelection(settings, previous, previousItem);
            using (var fixture = new BigModeNavigationFixture([first, previous], settings: settings))
            {
                Assert.Null(fixture.Vm.CurrentNode);
                fixture.Vm.PlayCurrentCommand.Execute(null);
                Assert.Same(first, fixture.Vm.CurrentNode);
                fixture.Vm.CaptureNavigationState();
            }
            Assert.Same(bookmark, settings.BigModeNavigation);
            Assert.Equal([previous.Id], settings.LastBigModeNavigationPath);
            Assert.Equal(previousItem.Id, settings.LastBigModeSelectedNodeId);
            Assert.True(settings.LastBigModeWasItemView);
            Assert.Equal(first.Id, settings.LastSelectedNodeId);
            Assert.Equal(sessionItem.Id, settings.LastSelectedMediaId);

            settings.RestoreBigModeNavigationOnStartup = true;
            using var reopened = new BigModeNavigationFixture([first, previous], settings: settings);
            Assert.Same(previous, reopened.Vm.CurrentNode);
            Assert.Same(previousItem, reopened.Vm.SelectedItem);
        });
    }

    [Fact]
    public async Task OptOut_AllowsHomeRoundTrip_AndBackKeepsHomeOpen()
    {
        BigModeNavigationFixture? fixture = null;
        Task? transition = null;
        var exits = 0;
        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                fixture = new BigModeNavigationFixture([new MediaNode("Library")], home: true, startOnHome: true,
                    settings: new AppSettings { RestoreBigModeNavigationOnStartup = false });
                fixture.Vm.RequestClose += () => { exits++; return Task.CompletedTask; };
                Assert.False(fixture.Vm.IsHomeActive);
                transition = fixture.Vm.ToggleHomeCommand.ExecuteAsync(null);
            });
            await transition!;
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                var vm = fixture!.Vm;
                Assert.True(vm.IsHomeActive);
                Press(vm, Key.Back);
                vm.HandleKeyboardKeyDown(Key.Back, KeyModifiers.None);
                vm.BackCommand.Execute(null);
                Assert.True(vm.IsHomeActive);
                Assert.Equal(0, exits);
                transition = vm.ToggleHomeCommand.ExecuteAsync(null);
            });
            await transition!;
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                var vm = fixture!.Vm;
                Assert.False(vm.IsHomeActive);
                Assert.Null(vm.CurrentNode);
                Press(vm, Key.Escape);
                Assert.Equal(1, exits);
            });
        }
        finally
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ => fixture?.Dispose());
        }
    }

    [Fact]
    public async Task KeyboardBack_HeldKeyMovesOneLevel_AndRapidPressesStayAtRoot() =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var child = new MediaNode("Child");
            var parent = new MediaNode("Parent") { Children = [child] };
            using var fixture = new BigModeNavigationFixture([parent]);
            fixture.Session.ActivateSelected();
            fixture.Session.ActivateSelected();
            fixture.Settings.KeyboardBindings.Back = "Q";
            fixture.Settings.KeyboardBindings.ExitBigMode = "F11";
            var vm = fixture.Vm;
            var exits = 0;
            vm.RequestClose += () => { exits++; return Task.CompletedTask; };

            Assert.True(vm.HandleKeyboardKeyDown(Key.Q, KeyModifiers.None));
            for (var index = 0; index < 12; index++) vm.HandleKeyboardKeyDown(Key.Q, KeyModifiers.None);
            Assert.Same(parent, vm.CurrentNode);
            Assert.Same(child, vm.SelectedCategory);
            vm.HandleKeyboardKeyUp(Key.Q);
            for (var index = 0; index < 12; index++) Press(vm, Key.Q);
            Assert.Null(vm.CurrentNode);
            Assert.Equal(0, exits);
            Press(vm, Key.F11);
            Assert.Equal(1, exits);
        });

    [Fact]
    public async Task ControllerBack_HoldsAndQueuedPressesStayInBigMode_ExplicitExitStillCloses() =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            var parent = new MediaNode("Parent") { Children = [new MediaNode("Child")] };
            using var fixture = new BigModeNavigationFixture([parent]);
            fixture.Session.ActivateSelected();
            fixture.Session.ActivateSelected();
            using var gamepad = new GamepadService(fixture.Settings, loadSdl: false);
            fixture.Set("_gamepadService", gamepad);
            gamepad.OnBack += () => fixture.Call("OnGamepadBack");
            gamepad.OnExitBigMode += () => fixture.Vm.DispatchControllerExit(() => { });
            var exits = 0;
            fixture.Vm.RequestClose += () => { exits++; return Task.CompletedTask; };

            for (var index = 0; index < 12; index++) Button(gamepad, GameControllerButton.B, true);
            dispatcher.RunJobs();
            Assert.Same(parent, fixture.Vm.CurrentNode);
            Button(gamepad, GameControllerButton.B, false);
            for (var index = 0; index < 12; index++)
            {
                Button(gamepad, GameControllerButton.B, true);
                Button(gamepad, GameControllerButton.B, false);
            }
            dispatcher.RunJobs();
            Assert.Null(fixture.Vm.CurrentNode);
            Assert.Equal(0, exits);
            Button(gamepad, GameControllerButton.Guide, true);
            dispatcher.RunJobs();
            Assert.Equal(1, exits);
        });

    [Fact]
    public async Task ThemeButtonAndKeyboardBack_KeepOverlayActionsSeparateFromExit() =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var parent = new MediaNode("Library") { Children = [new MediaNode("Child")] };
            using var fixture = new BigModeNavigationFixture([parent]);
            fixture.Session.ActivateSelected();
            fixture.Call("InitializeSystemMenu");
            var vm = fixture.Vm;
            var backButton = new ThemeButton { Command = vm.ExitBigModeCommand };
            var exits = 0;
            var appExits = 0;
            vm.RequestClose += () => { exits++; return Task.CompletedTask; };
            vm.RequestApplicationExit += () => { appExits++; return Task.CompletedTask; };

            Assert.True(vm.OpenSearch());
            vm.Search!.FocusResults();
            backButton.Activate();
            Assert.True(vm.Search.IsKeyboardFocused);
            Press(vm, Key.Back);
            Assert.False(vm.IsSearchOpen);
            Assert.Same(parent, vm.CurrentNode);

            Assert.True(vm.OpenAlphabetNavigation());
            Press(vm, Key.Back);
            Assert.False(vm.IsAlphabetNavigationOpen);
            vm.IsAchievementsOverlayOpen = true;
            Press(vm, Key.Back);
            Assert.False(vm.IsAchievementsOverlayOpen);

            vm.ToggleSystemMenu();
            SelectMenu(vm, BigModeSystemMenuEntryKind.ExitApplication);
            Assert.True(vm.IsExitConfirmationPage);
            Press(vm, Key.Back);
            Assert.True(vm.IsSystemMenuMainPage);
            Press(vm, Key.Back);
            Assert.False(vm.IsSystemMenuOpen);
            Assert.Same(parent, vm.CurrentNode);
            backButton.Activate();
            backButton.Activate();
            Assert.Null(vm.CurrentNode);
            Assert.Equal(0, exits);
            Assert.Equal(0, appExits);

            vm.ToggleSystemMenu();
            SelectMenu(vm, BigModeSystemMenuEntryKind.ExitApplication);
            vm.SelectedExitConfirmationIndex = 1;
            vm.ActivateSystemMenuSelection();
            Assert.Equal(1, appExits);
            Assert.Equal(0, exits);
            Press(vm, Key.Back);
            SelectMenu(vm, BigModeSystemMenuEntryKind.ExitBigMode);
            Assert.Equal(1, exits);
        });

    private static void Press(BigModeViewModel vm, Key key)
    {
        Assert.True(vm.HandleKeyboardKeyDown(key, KeyModifiers.None));
        vm.HandleKeyboardKeyUp(key);
    }

    private static void SelectMenu(BigModeViewModel vm, BigModeSystemMenuEntryKind kind)
    {
        vm.SelectedSystemMenuEntry = Assert.Single(vm.SystemMenuEntries, entry => entry.Kind == kind);
        vm.ActivateSystemMenuSelection();
    }

    private static void Button(GamepadService gamepad, GameControllerButton button, bool pressed) =>
        gamepad.ProcessEvent(new Event { Cbutton = new ControllerButtonEvent
        {
            Type = (uint)(pressed ? EventType.Controllerbuttondown : EventType.Controllerbuttonup),
            Which = 1, Button = (byte)button
        } });

    private sealed class ThemeButton : Button
    {
        public void Activate() => OnClick();
    }
}
